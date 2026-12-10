using System.Text.Json;
using DeutschTrainer.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DeutschTrainer.Tests;
public sealed class IntegrationTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private DbContextOptions<TrainerDb> Options => new DbContextOptionsBuilder<TrainerDb>().UseSqlite(connection).Options;
    private readonly MutableClock clock = new();
    public async Task InitializeAsync() { await connection.OpenAsync(); await using var db = new TrainerDb(Options); await db.Database.EnsureCreatedAsync(); }
    public async Task DisposeAsync() => await connection.DisposeAsync();
    private static Lesson Sample() => new(1, "day01", "Test lesson", [new("s1", CardKind.Sentence, "Hallo!", "Hello!"), new("s2", CardKind.Sentence, "Danke!", "Thanks!"), new("w1", CardKind.Vocabulary, "die Stadt", "the city")]);
    private static MemoryStream Stream(Lesson lesson) => new(JsonSerializer.SerializeToUtf8Bytes(lesson, Lessons.Json));
    private static async Task Import(TrainerDb db, Lesson lesson) { using var input = Stream(lesson); await Lessons.ImportAsync(db, input); }
    [Fact]
    public async Task TodaysCardsCanBeRepeatedAcrossRestartsWithoutChangingSchedules()
    {
        string snapshot;
        await using (var db = new TrainerDb(Options))
        {
            await Import(db, Sample());
            var study = new Study(db, clock);
            var u = await study.GetLearner(123, "UTC", 1080, default);
            while (await study.Next(u, 10, 5, default) != null)
            {
                u.Revealed = true;
                await study.Rate(u, u.PromptToken!, Rating.Good, default);
            }
            snapshot = JsonSerializer.Serialize(await db.Progress.OrderBy(p => p.CardId).ToListAsync());
            Assert.Equal(3, await study.ReviewAgain(u, default));
        }
        for (int round = 0; round < 2; round++)
        {
            await using var db = new TrainerDb(Options);
            var study = new Study(db, clock);
            var u = await study.GetLearner(123, "UTC", 1080, default);
            if (round > 0) Assert.Equal(3, await study.ReviewAgain(u, default));
            int count = 0;
            while (await study.Next(u, 10, 5, default) != null)
            {
                u.Revealed = true;
                var token = u.PromptToken!;
                await study.Rate(u, token, count++ == 0 ? Rating.Again : Rating.Good, default);
                Assert.Null(await study.Rate(u, token, Rating.Good, default));
                Assert.True(count < 8);
            }
            Assert.Equal(4, count);
            Assert.Equal(3, await db.Reviews.CountAsync());
            Assert.Equal(snapshot, JsonSerializer.Serialize(await db.Progress.OrderBy(p => p.CardId).ToListAsync()));
        }
        clock.Now = clock.Now.AddDays(1);
        await using (var db = new TrainerDb(Options))
        {
            var study = new Study(db, clock);
            Assert.Equal(0, await study.ReviewAgain(await study.GetLearner(123, "UTC", 1080, default), default));
        }
    }
    [Fact]
    public async Task ImportIsIdempotentAndRejectsIdentityChanges()
    {
        await using var db = new TrainerDb(Options); var lesson = Sample();
        await Import(db, lesson); await Import(db, lesson); Assert.Equal(3, await db.Cards.CountAsync());
        var invalid = lesson with { Cards = [lesson.Cards[0] with { German = "Tschüss!" }, new("s3", CardKind.Sentence, "Ja!", "Yes!")] };
        await Assert.ThrowsAsync<InvalidDataException>(() => Import(db, invalid));
        Assert.Equal(3, await db.Cards.CountAsync()); Assert.Equal("Hallo!", (await db.Cards.FindAsync("s1"))!.German);
    }
    [Fact]
    public async Task DuplicateIdsRejectedWithoutWrites()
    {
        await using var db = new TrainerDb(Options); var lesson = Sample();
        await Assert.ThrowsAsync<InvalidDataException>(() => Import(db, lesson with { Cards = [lesson.Cards[0], lesson.Cards[0]] }));
        Assert.Empty(await db.Cards.ToListAsync());
    }
    [Fact]
    public async Task RatingIsDurableAndIdempotentAcrossContexts()
    {
        string token;
        await using (var db = new TrainerDb(Options))
        {
            await Import(db, Sample()); var study = new Study(db, clock); var u = await study.GetLearner(123, "UTC", 1080, default);
            Assert.Equal("s1", (await study.Next(u, 10, 5, default))!.Id);
            token = u.PromptToken!; Assert.Null(await study.Rate(u, token, Rating.Good, default));
            u.Revealed = true; await db.SaveChangesAsync();
        }
        await using (var db = new TrainerDb(Options))
        {
            var study = new Study(db, clock); var u = (await db.Learners.FindAsync(123L))!;
            Assert.NotNull(await study.Rate(u, token, Rating.Good, default));
            Assert.Null(await study.Rate(u, token, Rating.Good, default));
            Assert.Equal(1, await db.Reviews.CountAsync()); Assert.Equal(1, (await study.Stats(u, default)).TodayNew);
        }
    }
    [Fact]
    public async Task LimitsAndDuePriorityAndModeRotation()
    {
        await using var db = new TrainerDb(Options); await Import(db, Sample()); var study = new Study(db, clock);
        var u = await study.GetLearner(1, "UTC", 1080, default);
        Assert.Equal("s1", (await study.Next(u, 1, 1, default))!.Id);
        u.Revealed = true; await study.Rate(u, u.PromptToken!, Rating.Again, default);
        Assert.Equal("w1", (await study.Next(u, 1, 1, default))!.Id);
        u.Revealed = true; await study.Rate(u, u.PromptToken!, Rating.Good, default);
        // The regular queue is exhausted, so the failed card is returned immediately.
        Assert.Equal("s1", (await study.Next(u, 1, 1, default))!.Id); Assert.Equal(Exercise.Reading, u.ActiveMode);
        u.Revealed = true; await study.Rate(u, u.PromptToken!, Rating.Good, default);
        Assert.Null(await study.Next(u, 1, 1, default));
        clock.Now = clock.Now.AddMinutes(11);
        Assert.Null(await study.Next(u, 1, 1, default));
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal("s1", (await study.Next(u, 1, 1, default))!.Id); Assert.Equal(Exercise.Listening, u.ActiveMode);
        u.Revealed = true; await study.Rate(u, u.PromptToken!, Rating.Good, default);
        clock.Now = clock.Now.AddDays(1);
        Assert.NotNull(await study.Next(u, 1, 1, default));
    }
    [Fact]
    public async Task AudioCachePersistsSeparatesSpeedAndRecoversInvalidFileId()
    {
        var speech = new FakeSpeech(); var transport = new FakeTransport();
        await using (var db = new TrainerDb(Options))
        {
            var a = new AudioService(db, speech, transport, "bot1");
            await a.Send(1, "Hallo", false, default); await a.Send(1, "Hallo", true, default);
        }
        await using (var db = new TrainerDb(Options))
        {
            var a = new AudioService(db, speech, transport, "bot1");
            await a.Send(1, "Hallo", false, default); Assert.Equal(2, speech.Calls); Assert.Equal(1, transport.Hits);
            transport.Invalid = true; await a.Send(1, "Hallo", false, default); Assert.Equal(2, speech.Calls);
            Assert.Equal(2, await db.Audio.CountAsync());
            transport.Invalid = false; await new AudioService(db, speech, transport, "bot2").Send(1, "Hallo", false, default);
            Assert.Equal(2, speech.Calls);
            Assert.Equal(2, await db.CachedSpeech.CountAsync());
        }
    }
    [Fact]
    public async Task ChangingSpeechProviderDoesNotReuseAnotherProvidersAudio()
    {
        await using var db = new TrainerDb(Options);
        var transport = new FakeTransport();
        var first = new FakeSpeech { Identity = "azure" };
        var second = new FakeSpeech { Identity = "edge" };
        await new AudioService(db, first, transport, "bot").Send(1, "Hallo", false, default);
        await new AudioService(db, second, transport, "bot").Send(1, "Hallo", false, default);
        await new AudioService(db, second, transport, "bot").Send(1, "Hallo", false, default);
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.Equal(1, transport.Hits);
        Assert.Equal(2, await db.Audio.CountAsync());
    }

    [Fact]
    public async Task ActiveTelegramMessageSurvivesRatingAndContextRestart()
    {
        string oldToken;
        await using (var db = new TrainerDb(Options))
        {
            await Import(db, Sample());
            var study = new Study(db, clock);
            var u = await study.GetLearner(123, "UTC", 1080, default);
            await study.Next(u, 10, 5, default);
            oldToken = u.PromptToken!;
            u.Revealed = true;
            db.PromptMessages.Add(new PromptMessage { LearnerId = u.Id, MessageId = 42, HasAudio = true, Slow = true });
            await db.SaveChangesAsync();
            Assert.NotNull(await study.Rate(u, oldToken, Rating.Good, default));
            Assert.NotNull(await study.Next(u, 10, 5, default));
            Assert.NotEqual(oldToken, u.PromptToken);
        }
        await using (var db = new TrainerDb(Options))
        {
            var u = (await db.Learners.FindAsync(123L))!;
            var prompt = (await db.PromptMessages.FindAsync(123L))!;
            Assert.Equal(42, prompt.MessageId);
            Assert.True(prompt.HasAudio);
            Assert.True(prompt.Slow);
            Assert.Null(await new Study(db, clock).Rate(u, oldToken, Rating.Good, default));
            Assert.Equal(1, await db.Reviews.CountAsync());
        }
    }

    [Fact]
    public async Task RichAudioPresenterReusesIdsAndReuploadsCachedMp3()
    {
        await using var db = new TrainerDb(Options);
        var speech = new FakeSpeech();
        var transport = new FakeTransport();
        var service = new AudioService(db, speech, transport, "rich");
        int uploads = 0, hits = 0;
        bool invalid = false;
        Task<string?> Cached(string id, CancellationToken ct)
        { hits++; return Task.FromResult(invalid ? null : id); }
        Task<string> Upload(byte[] bytes, CancellationToken ct)
        { return Task.FromResult("rich-file" + ++uploads); }
        await service.Send("Hallo", false, Cached, Upload, default);
        await service.Send("Hallo", false, Cached, Upload, default);
        await service.Send("Hallo", true, Cached, Upload, default);
        Assert.Equal(2, speech.Calls);
        Assert.Equal(1, hits);
        invalid = true;
        await service.Send("Hallo", false, Cached, Upload, default);
        Assert.Equal(2, speech.Calls);
        Assert.Equal(3, uploads);
        Assert.Equal(2, await db.Audio.CountAsync());
        Assert.Equal(0, transport.Uploads);
    }

    [Fact]
    public async Task ResumeKeepsRevealedCardWhenTelegramMessageIsMissing()
    {
        string token;
        await using (var db = new TrainerDb(Options))
        {
            await Import(db, Sample());
            var study = new Study(db, clock);
            var u = await study.GetLearner(123, "UTC", 1080, default);
            Assert.Equal("s1", (await study.Next(u, 10, 5, default))!.Id);
            token = u.PromptToken!;
            u.Revealed = true;
            await db.SaveChangesAsync();
        }
        await using (var db = new TrainerDb(Options))
        {
            var study = new Study(db, clock);
            var u = await study.GetLearner(123, "UTC", 1080, default);
            Assert.Null(await db.PromptMessages.FindAsync(123L));
            Assert.Equal("s1", (await study.Next(u, 10, 5, default))!.Id);
            Assert.Equal(token, u.PromptToken);
            Assert.True(u.Revealed);
            db.PromptMessages.Add(new PromptMessage { LearnerId = u.Id, MessageId = 100, HasAudio = true });
            await db.SaveChangesAsync();
            Assert.NotNull(await study.Rate(u, token, Rating.Good, default));
            Assert.Null(await study.Rate(u, token, Rating.Good, default));
            Assert.Single(await db.Reviews.ToListAsync());
        }
    }

    [Fact]
    public async Task DashboardUsesPrivateHistoryAndFillsMissingDays()
    {
        await using var db = new TrainerDb(Options);
        await Import(db, Sample());
        var study = new Study(db, clock);
        var u = await study.GetLearner(123, "UTC", 1080, default);
        var other = await study.GetLearner(456, "UTC", 1080, default);
        var empty = await ProgressDashboard.Load(db, study, u, 7, default);
        Assert.Equal(7, empty.Activity.Count);
        Assert.All(empty.Activity, day => Assert.Equal(0, day.Reviews));
        Assert.Null(empty.Ratings.RecallPercent);
        Assert.Equal(0, empty.Sentences.Introduced);
        Assert.Equal(2, empty.Sentences.Total);
        Assert.Equal(1, empty.Vocabulary.Total);
        await study.Next(other, 10, 5, default);
        other.Revealed = true;
        await study.Rate(other, other.PromptToken!, Rating.Easy, default);
        clock.Now = clock.Now.AddDays(-8);
        await study.Next(u, 10, 5, default);
        u.Revealed = true;
        await study.Rate(u, u.PromptToken!, Rating.Good, default);
        clock.Now = clock.Now.AddDays(8);
        await study.Next(u, 10, 5, default);
        u.Revealed = true;
        await study.Rate(u, u.PromptToken!, Rating.Again, default);
        var week = await ProgressDashboard.Load(db, study, u, 7, default);
        Assert.Equal(1, week.Ratings.Total);
        Assert.Equal(1, week.Ratings.Again);
        Assert.Equal(0d, week.Ratings.RecallPercent!.Value);
        Assert.Equal(1, week.Activity.Last().Reviews);
        Assert.Equal(0, week.Activity.Last().NewCards);
        Assert.Equal(1, week.Listening);
        Assert.Equal(1, week.Sentences.Introduced);
        Assert.Equal(2, week.TotalReviews);
        Assert.Equal(0, week.Upcoming[0].Count);
        Assert.Equal(1, week.Summary.PendingRetries);
        var month = await ProgressDashboard.Load(db, study, u, 30, default);
        Assert.Equal(30, month.Activity.Count);
        Assert.Equal(2, month.Ratings.Total);
        Assert.Equal(50d, month.Ratings.RecallPercent!.Value);
        Assert.Equal(1, month.Activity.Sum(x => x.NewCards));
        Assert.Equal(1, month.Reading);
    }

    [Theory]
    [InlineData(Rating.Again, 2)]
    [InlineData(Rating.Hard, 5)]
    public async Task RetryTakesPriorityAfterOtherCards(Rating rating, int delay)
    {
        await using var db = new TrainerDb(Options);
        var lesson = new Lesson(1, "retry", "Retry test", Enumerable.Range(1, 9)
            .Select(i => new LessonCard($"c{i}", CardKind.Sentence, $"Satz {i}", $"Sentence {i}")).ToList());
        await Import(db, lesson);
        var study = new Study(db, clock);
        var u = await study.GetLearner(1, "UTC", 1080, default);
        async Task Rate(Rating value)
        {
            u.Revealed = true;
            Assert.NotNull(await study.Rate(u, u.PromptToken!, value, default));
        }
        Assert.Equal("c1", (await study.Next(u, 9, 0, default))!.Id);
        await Rate(rating);
        for (int i = 2; i <= delay + 1; i++)
        {
            Assert.Equal($"c{i}", (await study.Next(u, 9, 0, default))!.Id);
            await Rate(Rating.Good);
        }
        Assert.Equal("c1", (await study.Next(u, 9, 0, default))!.Id);
        Assert.Equal(Exercise.Reading, u.ActiveMode);
        await Rate(Rating.Good);
        Assert.Empty(await db.RetryCards.ToListAsync());
        Assert.Equal(delay + 1, await db.Reviews.CountAsync());
        Assert.Equal($"c{delay + 2}", (await study.Next(u, 9, 0, default))!.Id);
    }

    [Fact]
    public async Task RetrySurvivesRestartAndRepeatedFailureWithoutInflatingFsrs()
    {
        double stability, difficulty;
        string oldToken;
        await using (var db = new TrainerDb(Options))
        {
            await Import(db, Sample());
            var study = new Study(db, clock);
            var u = await study.GetLearner(123, "UTC", 1080, default);
            Assert.Equal("s1", (await study.Next(u, 1, 0, default))!.Id);
            u.Revealed = true;
            oldToken = u.PromptToken!;
            var p = (await study.Rate(u, oldToken, Rating.Hard, default))!;
            stability = p.Stability; difficulty = p.Difficulty;
            Assert.Single(await db.RetryCards.ToListAsync());
            Study.Clear(u); await db.SaveChangesAsync(); // pause does not drop pending retries
        }
        await using (var db = new TrainerDb(Options))
        {
            var study = new Study(db, clock);
            var u = (await db.Learners.FindAsync(123L))!;
            Assert.Equal("s1", (await study.Next(u, 1, 0, default))!.Id);
            u.Revealed = true;
            Assert.Null(await study.Rate(u, oldToken, Rating.Good, default));
            var retryToken = u.PromptToken!;
            Assert.NotNull(await study.Rate(u, retryToken, Rating.Again, default));
            Assert.Null(await study.Rate(u, retryToken, Rating.Good, default));
            clock.Now = clock.Now.AddMinutes(20);
            Assert.Equal("s1", (await study.Next(u, 1, 0, default))!.Id);
            u.Revealed = true;
            Assert.NotNull(await study.Rate(u, u.PromptToken!, Rating.Hard, default));
            Assert.Equal("s1", (await study.Next(u, 1, 0, default))!.Id);
            u.Revealed = true;
            var p = (await study.Rate(u, u.PromptToken!, Rating.Easy, default))!;
            Assert.Equal(stability, p.Stability);
            Assert.Equal(difficulty, p.Difficulty);
            Assert.Equal(1, p.Reviews);
            Assert.Equal(Study.StartOfDayUtc(u, Study.CalendarDate(u, study.Now).AddDays(1)), p.DueUtc);
            Assert.Single(await db.Reviews.ToListAsync());
            Assert.Empty(await db.RetryCards.ToListAsync());
            Assert.Null(await study.Next(u, 1, 0, default));
            Assert.Equal(0, (await study.Stats(u, default)).PendingRetries);
        }
    }

    [Fact]
    public async Task MultipleFailedCardsRotateWhenNoRegularCardsRemain()
    {
        await using var db = new TrainerDb(Options);
        await Import(db, Sample());
        var study = new Study(db, clock);
        var u = await study.GetLearner(1, "UTC", 1080, default);
        async Task Rate(Rating value)
        {
            u.Revealed = true;
            await study.Rate(u, u.PromptToken!, value, default);
        }
        Assert.Equal("s1", (await study.Next(u, 2, 0, default))!.Id);
        await Rate(Rating.Again);
        Assert.Equal("s2", (await study.Next(u, 2, 0, default))!.Id);
        await Rate(Rating.Again);
        Assert.Equal("s1", (await study.Next(u, 2, 0, default))!.Id);
        await Rate(Rating.Again);
        Assert.Equal("s2", (await study.Next(u, 2, 0, default))!.Id);
        await Rate(Rating.Good);
        Assert.Equal("s1", (await study.Next(u, 2, 0, default))!.Id);
        await Rate(Rating.Good);
        Assert.Null(await study.Next(u, 2, 0, default));
        Assert.Equal(2, await db.Reviews.CountAsync());
    }

    [Fact]
    public async Task ExistingDatabaseGetsRetryTableWithoutResettingProgress()
    {
        await using var db = new TrainerDb(Options);
        await Import(db, Sample());
        var study = new Study(db, clock);
        var u = await study.GetLearner(1, "UTC", 1080, default);
        await study.Next(u, 2, 0, default);
        u.Revealed = true;
        await study.Rate(u, u.PromptToken!, Rating.Good, default);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE RetryCards;");
        await db.EnsureRetrySchemaAsync();
        await db.EnsureRetrySchemaAsync();
        Assert.Single(await db.Progress.ToListAsync());
        Assert.Equal("s2", (await study.Next(u, 2, 0, default))!.Id);
        u.Revealed = true;
        await study.Rate(u, u.PromptToken!, Rating.Again, default);
        Assert.Single(await db.RetryCards.ToListAsync());
        Assert.Equal(2, await db.Reviews.CountAsync());
    }

    [Fact]
    public async Task AudioSpeedIsPrivateAndPersistsAcrossContexts()
    {
        await using (var db = new TrainerDb(Options))
        {
            var study = new Study(db, clock);
            var u = await study.GetLearner(1, "UTC", 1080, default);
            var other = await study.GetLearner(2, "UTC", 1080, default);
            Assert.False(await study.SlowAudio(u, default));
            await study.SetAudioSpeed(u, true, default);
            Assert.False(await study.SlowAudio(other, default));
        }
        await using (var db = new TrainerDb(Options))
        {
            var study = new Study(db, clock);
            var u = await study.GetLearner(1, "UTC", 1080, default);
            Assert.True(await study.SlowAudio(u, default));
            await study.SetAudioSpeed(u, false, default);
            Assert.False(await study.SlowAudio(u, default));
        }
    }

    [Fact]
    public async Task CalendarDateEligibilityIgnoresTimeAndUsesLearnerTimeZone()
    {
        await using var db = new TrainerDb(Options);
        await Import(db, Sample());
        var study = new Study(db, clock);
        var u = await study.GetLearner(1, "Asia/Tehran", 1080, default);
        clock.Now = new DateTimeOffset(2026, 11, 28, 20, 25, 0, TimeSpan.Zero);
        Assert.Equal("s1", (await study.Next(u, 1, 0, default))!.Id);
        u.Revealed = true;
        await study.Rate(u, u.PromptToken!, Rating.Again, default);
        Assert.Equal("s1", (await study.Next(u, 1, 0, default))!.Id);
        u.Revealed = true;
        var p = (await study.Rate(u, u.PromptToken!, Rating.Good, default))!;
        Assert.Equal(new DateTime(2026, 11, 28, 20, 30, 0, DateTimeKind.Utc), p.DueUtc);
        Assert.Equal(0, (await study.Stats(u, default)).Due);
        Assert.Null(await study.Next(u, 1, 0, default));
        clock.Now = clock.Now.AddMinutes(5);
        Assert.Equal(1, (await study.Stats(u, default)).Due);
        Assert.Equal("s1", (await study.Next(u, 1, 0, default))!.Id);
    }

    [Fact]
    public async Task LegacyDueTimestampIsEligibleForItsCalendarDateButNotSameReviewDate()
    {
        await using var db = new TrainerDb(Options);
        await Import(db, Sample());
        var study = new Study(db, clock);
        var u = await study.GetLearner(1, "UTC", 1080, default);
        await study.Next(u, 1, 0, default);
        u.Revealed = true;
        var p = (await study.Rate(u, u.PromptToken!, Rating.Good, default))!;
        p.DueUtc = study.Now.AddHours(1); await db.SaveChangesAsync();
        Assert.Equal(0, (await study.Stats(u, default)).Due);
        Assert.Null(await study.Next(u, 1, 0, default));
        clock.Now = clock.Now.AddDays(1);
        p.DueUtc = study.Now.AddHours(9); await db.SaveChangesAsync();
        Assert.Equal(1, (await study.Stats(u, default)).Due);
        Assert.Equal("s1", (await study.Next(u, 1, 0, default))!.Id);
    }

    [Fact]
    public async Task AudioSynthesisSurvivesFailedUploadAndDbReopen()
    {
        var speech = new FakeSpeech();
        var transport = new FakeTransport();
        await using (var db = new TrainerDb(Options))
        {
            var service = new AudioService(db, speech, transport, "bot");
            await Assert.ThrowsAsync<IOException>(() => service.Send("Guten Morgen", false,
                (_, _) => Task.FromResult<string?>(null),
                (_, _) => Task.FromException<string>(new IOException("Temporary upload failure")), default));
            Assert.Equal(1, speech.Calls);
            Assert.Single(await db.CachedSpeech.ToListAsync());
            Assert.Empty(await db.Audio.ToListAsync());
        }
        await using (var db = new TrainerDb(Options))
        {
            var service = new AudioService(db, speech, transport, "bot");
            await service.Send(1, "Guten Morgen", false, default);
            await service.Send(1, "Guten Morgen", false, default);
            Assert.Equal(1, speech.Calls);
            Assert.Equal(1, transport.Uploads);
            Assert.Equal(1, transport.Hits);
        }
    }

    [Fact]
    public async Task SpeechCacheSchemaUpgradePreservesExistingTelegramIds()
    {
        await using var db = new TrainerDb(Options);
        db.Audio.Add(new AudioEntry { Key = "old", FileId = "telegram-id" });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE CachedSpeech;");
        await db.EnsureSpeechCacheSchemaAsync();
        await db.EnsureSpeechCacheSchemaAsync();
        Assert.Equal("telegram-id", (await db.Audio.FindAsync("old"))!.FileId);
        Assert.Empty(await db.CachedSpeech.ToListAsync());
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class FakeSpeech : ISpeech
    {
        public int Calls; public string Identity = "fake"; public string CacheIdentity => Identity;
        public Task<byte[]> Generate(string text, bool slow, CancellationToken ct) { Calls++; return Task.FromResult(new byte[] {1}); }
    }
    private sealed class FakeTransport : IAudioTransport
    {
        public int Hits, Uploads; public bool Invalid;
        public Task<string?> TrySendCached(long chat, string fileId, bool slow, CancellationToken ct) { Hits++; return Task.FromResult(Invalid ? null : fileId); }
        public Task<string> Upload(long chat, byte[] bytes, bool slow, CancellationToken ct) => Task.FromResult("file" + ++Uploads);
    }
}
