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
        Assert.Null(await study.Next(u, 1, 1, default));
        clock.Now = clock.Now.AddMinutes(11);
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
            transport.Invalid = true; await a.Send(1, "Hallo", false, default); Assert.Equal(3, speech.Calls);
            Assert.Equal(2, await db.Audio.CountAsync());
            transport.Invalid = false; await new AudioService(db, speech, transport, "bot2").Send(1, "Hallo", false, default);
            Assert.Equal(4, speech.Calls);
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
    public async Task RichAudioPresenterReusesIdsAndRegeneratesOnlyInvalidFiles()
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
        Assert.Equal(3, speech.Calls);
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
        Assert.Equal(1, week.Upcoming[0].Count);
        var month = await ProgressDashboard.Load(db, study, u, 30, default);
        Assert.Equal(30, month.Activity.Count);
        Assert.Equal(2, month.Ratings.Total);
        Assert.Equal(50d, month.Ratings.RecallPercent!.Value);
        Assert.Equal(1, month.Activity.Sum(x => x.NewCards));
        Assert.Equal(1, month.Reading);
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
