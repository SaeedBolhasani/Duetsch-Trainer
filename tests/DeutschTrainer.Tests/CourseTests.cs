using System.Net;
using System.Text;
using System.Text.Json;
using DeutschTrainer.Bot;
using DeutschTrainer.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Xunit;

namespace DeutschTrainer.Tests;

public sealed class CourseTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
    private TrainerDb Db(string course = "de-en", long? id = null)
    {
        var db = new TrainerDb(new DbContextOptionsBuilder<TrainerDb>().UseSqlite(connection).Options);
        db.SetScope(course, id);
        return db;
    }
    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        await using var db = Db();
        await db.Database.EnsureCreatedAsync();
    }
    public async Task DisposeAsync() => await connection.DisposeAsync();
    private static MemoryStream Input(Lesson lesson) => new(JsonSerializer.SerializeToUtf8Bytes(lesson, Lessons.Json));
    private static async Task Import(TrainerDb db, Lesson lesson)
    {
        using var input = Input(lesson);
        await Lessons.ImportAsync(db, input);
    }

    [Fact]
    public async Task CoursesAndPrivateUploadsHaveIndependentIdentitiesAndProgress()
    {
        await using (var db = Db())
            await Import(db, new(1, "old", "Legacy", [new("word-001", CardKind.Vocabulary, "Hallo", "Hello")]));
        await using (var db = Db("en-fa"))
            await Import(db, Onboarding.Sample("en-fa")); // shared course content
        foreach (long id in new long[] { 101, 202 })
        {
            await using var db = Db("en-fa", id);
            await Import(db, Onboarding.Sample("en-fa")); // identical user IDs must not collide
            await Import(db, Onboarding.Sample("en-fa"));
            Assert.Equal(2, await db.Cards.CountAsync());
            Assert.All(await db.Cards.ToListAsync(), c => Assert.True(c.OwnerId == 0 || c.OwnerId == id));
            var study = new Study(db, TimeProvider.System);
            var learner = await study.GetLearner(id, "UTC", 1080, default);
            var card = await study.Next(learner, 0, 5, default);
            Assert.NotNull(card);
            Assert.Equal("en-fa", card.CourseId);
            learner.Revealed = true;
            await study.Rate(learner, learner.PromptToken!, Rating.Again, default);
            Assert.Equal(1, await db.Progress.CountAsync());
            Assert.Equal(1, await db.RetryCards.CountAsync());
            Assert.All(await db.Reviews.ToListAsync(), r => Assert.Equal(id, r.LearnerId));
            var data = await ProgressDashboard.Load(db, study, learner, 7, default);
            Assert.Equal(2, data.Summary.Cards);
            Assert.Equal(1, data.Summary.Learned);
            Assert.Equal(1, data.Summary.PendingRetries);
        }
        await using (var db = Db("de-en", 303))
        {
            Assert.Equal("word-001", (await db.Cards.SingleAsync()).Id);
            Assert.Empty(await db.Progress.ToListAsync());
            var study = new Study(db, TimeProvider.System);
            var learner = await study.GetLearner(303, "UTC", 1080, default);
            Assert.Equal(1, (await study.Stats(learner, default)).Cards);
        }
    }

    [Fact]
    public async Task WrongCourseAndForgedActiveCardsCannotBeImportedOrRated()
    {
        await using (var db = Db()) await Import(db, Onboarding.Sample("de-en"));
        await using (var db = Db("en-fa", 101))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Import(db, Onboarding.Sample("de-en")));
            await Assert.ThrowsAsync<InvalidDataException>(() => Import(db,
                new(1, "legacy", "Wrong language", [new("x", CardKind.Vocabulary, "Hallo", "Hello")])));
            Assert.Empty(await db.Cards.ToListAsync());
            var study = new Study(db, TimeProvider.System);
            var learner = await study.GetLearner(101, "UTC", 1080, default);
            learner.ActiveCardId = "word-001"; learner.PromptToken = "forged"; learner.Revealed = true;
            await db.SaveChangesAsync();
            Assert.Null(await study.Rate(learner, "forged", Rating.Good, default));
            Assert.Null(await study.Next(learner, 10, 5, default));
            Assert.Null(learner.ActiveCardId);
        }
        await using (var db = Db("de-en", 101))
            await Assert.ThrowsAsync<InvalidOperationException>(() => new Study(db, TimeProvider.System).GetLearner(101, "UTC", 1080, default));
    }

    [Fact]
    public async Task UploadCannotChangeSharedSeedOrItsLearningIdentity()
    {
        var sample = Onboarding.Sample("en-fa");
        await using (var db = Db("en-fa")) await Import(db, sample);
        await using (var db = Db("en-fa", 101))
        {
            await Import(db, sample);
            var changed = sample with { Cards = [sample.Cards[0] with { Meaning = "معنی متفاوت" }] };
            await Assert.ThrowsAsync<InvalidDataException>(() => Import(db, changed));
            Assert.Equal(2, await db.Cards.CountAsync());
        }
        await using (var db = Db("en-fa"))
            Assert.Equal("فرصت", (await db.Cards.SingleAsync()).Meaning);
    }

    [Fact]
    public async Task SeedIsExactly504UniqueOriginalCardsAndIdempotentAlongsideGerman()
    {
        await using (var db = Db()) await Import(db, Onboarding.Sample("de-en"));
        await using (var db = Db("en-fa"))
        {
            var file = Path.Combine(AppContext.BaseDirectory, "curated-504.json");
            for (int i = 0; i < 2; i++)
            {
                await using var stream = File.OpenRead(file);
                Assert.Equal(504, await Lessons.ImportAsync(db, stream));
            }
            var cards = await db.Cards.ToListAsync();
            Assert.Equal(504, cards.Count);
            Assert.Equal(504, cards.Select(c => c.German).Distinct().Count());
            Assert.All(cards, c =>
            {
                Assert.Equal(CardKind.Vocabulary, c.Kind);
                Assert.Contains(c.Meaning, ch => ch >= '\u0600' && ch <= '\u06ff');
                Assert.DoesNotContain("?", c.Meaning);
                Assert.Equal(0, c.OwnerId);
            });
        }
        await using (var db = Db()) Assert.Single(await db.Cards.ToListAsync());
    }

    [Theory]
    [InlineData("en-fa")]
    [InlineData("de-en")]
    public async Task DownloadableSamplesMatchBotAndRoundTrip(string course)
    {
        await using var db = Db(course, 101);
        await using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, $"sample-{course}.json"));
        var lesson = await JsonSerializer.DeserializeAsync<Lesson>(file, Lessons.Json);
        Assert.Equal(JsonSerializer.Serialize(Onboarding.Sample(course), Lessons.Json), JsonSerializer.Serialize(lesson, Lessons.Json));
        file.Position = 0;
        Assert.Equal(1, await Lessons.ImportAsync(db, file));
    }

    [Fact]
    public async Task AdditiveUpgradeIsRepeatableAndPreservesLegacyHistoryQueueAndCache()
    {
        await using (var db = Db())
        {
            await Import(db, new(1, "old", "Legacy", [new("original-id", CardKind.Vocabulary, "Hallo", "Hello")]));
            var study = new Study(db, TimeProvider.System);
            var learner = await study.GetLearner(101, "UTC", 1080, default);
            await study.Next(learner, 0, 5, default);
            learner.Revealed = true;
            await study.Rate(learner, learner.PromptToken!, Rating.Again, default);
            db.Audio.Add(new AudioEntry { Key = "old-key", FileId = "old-file" });
            db.CachedSpeech.Add(new CachedSpeech { Key = "old-speech", Bytes = [1, 2, 3] });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Cards DROP COLUMN CourseId;");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Cards DROP COLUMN OwnerId;");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Learners DROP COLUMN CourseId;");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Learners DROP COLUMN Onboarded;");
        }
        await using (var db = Db())
        {
            await db.UpgradeCourses(); await db.UpgradeCourses();
            Assert.Equal("original-id", (await db.Cards.SingleAsync()).Id);
            Assert.Equal("de-en", (await db.Learners.SingleAsync()).CourseId);
            Assert.Single(await db.Progress.ToListAsync());
            Assert.Single(await db.Reviews.ToListAsync());
            Assert.Single(await db.RetryCards.ToListAsync());
            Assert.Equal("old-file", (await db.Audio.SingleAsync()).FileId);
            Assert.Equal(new byte[] { 1, 2, 3 }, (await db.CachedSpeech.SingleAsync()).Bytes);
            var study = new Study(db, TimeProvider.System);
            Assert.Equal("original-id", (await study.Next(await db.Learners.SingleAsync(), 0, 5, default))!.Id);
        }
    }

    [Fact]
    public async Task OnboardingPersistsOnlyAfterTelegramAllowsGreetingAndSample()
    {
        await using var db = Db("en-fa", 101);
        var learner = await new Study(db, TimeProvider.System).GetLearner(101, "UTC", 1080, default);
        var config = new Settings("123:TEST", [101], "unused", "westeurope", "", "de-DE-KatjaNeural", "UTC", 1080, 10, 5, "lessons", "edge")
            { Learners = new() { [101] = new("en-fa", "نام آزمایشی") } };
        var transport = new FakeTelegram();
        var bot = new TelegramBotClient(config.Token, new HttpClient(transport));
        await Assert.ThrowsAnyAsync<Exception>(() => Onboarding.Send(bot, config, db, learner, default));
        Assert.False(learner.Onboarded);
        transport.Permit = true;
        await Onboarding.Send(bot, config, db, learner, default);
        Assert.True(learner.Onboarded);
        Assert.Contains(transport.Bodies, b => b.Contains("نام آزمایشی"));
        Assert.Contains(transport.Bodies, b => b.Contains("sample-en-fa.json"));
        Assert.Contains(transport.Bodies, b => b.Contains("ChatGPT"));
        Assert.Contains(transport.Bodies, b => b.Contains("504 Absolutely Essential Words"));
    }

    [Fact]
    public async Task SampleCommandAndExportRespectConfiguredLearnerAndCourse()
    {
        foreach (long id in new long[] { 101, 202 })
        {
            await using var db = Db("en-fa", id);
            await Import(db, Onboarding.Sample("en-fa"));
            var study = new Study(db, TimeProvider.System);
            var learner = await study.GetLearner(id, "UTC", 1080, default);
            learner.Onboarded = true;
            await study.Next(learner, 0, 5, default);
            learner.Revealed = true;
            await study.Rate(learner, learner.PromptToken!, Rating.Again, default);
        }
        // Even a preexisting inconsistent row for this user in another course
        // must never appear in their progress export.
        await using (var db = Db())
        {
            await Import(db, Onboarding.Sample("de-en"));
            db.Progress.Add(new Progress { LearnerId = 101, CardId = "word-001" });
            await db.SaveChangesAsync();
        }
        await using (var db = Db("en-fa", 101))
        {
            var config = new Settings("123:TEST", [101, 202], "unused", "westeurope", "", "de-DE-KatjaNeural", "UTC", 1080, 10, 5, "lessons", "edge")
                { Learners = new() { [101] = new("en-fa", ""), [202] = new("en-fa", "") } };
            var transport = new FakeTelegram { Permit = true };
            var bot = new TelegramBotClient(config.Token, new HttpClient(transport));
            var study = new Study(db, TimeProvider.System);
            var handler = new BotHandler(bot, config, db, study,
                new AudioService(db, new EdgeSpeech("en-US-JennyNeural"), new TelegramAudio(bot), "fake-bot"));
            Telegram.Bot.Types.Update Command(string text) => new()
            {
                Message = new Telegram.Bot.Types.Message
                {
                    From = new Telegram.Bot.Types.User { Id = 101, FirstName = "Test" },
                    Chat = new Telegram.Bot.Types.Chat { Id = 101, Type = Telegram.Bot.Types.Enums.ChatType.Private },
                    Text = text
                }
            };
            await handler.Handle(Command("/sample"), default);
            Assert.Contains(transport.Bodies, b => b.Contains("sample-en-fa.json"));
            transport.Bodies.Clear();
            await handler.Handle(Command("/export"), default);
            var multipart = Assert.Single(transport.Bodies);
            using var json = JsonDocument.Parse(multipart[multipart.IndexOf('{')..(multipart.LastIndexOf('}') + 1)]);
            var root = json.RootElement;
            Assert.Equal("en-fa", root.GetProperty("courseId").GetString());
            foreach (string collection in new[] { "progress", "reviews", "retries" })
            {
                var row = Assert.Single(root.GetProperty(collection).EnumerateArray());
                Assert.Equal(101, row.GetProperty("learnerId").GetInt64());
                Assert.StartsWith("en-fa:101:", row.GetProperty("cardId").GetString());
            }
            var card = Assert.Single(root.GetProperty("cards").EnumerateArray());
            Assert.Equal("en-fa", card.GetProperty("courseId").GetString());
            Assert.Equal(101, card.GetProperty("ownerId").GetInt64());
        }
    }

    [Fact]
    public void SpeechUsesCourseLocaleAndUiKeepsCallbackActionsStable()
    {
        Assert.Contains("xml:lang=\"en-US\"", AzureSpeech.Ssml("hello", false, "en-US-JennyNeural"));
        Assert.Contains("xml:lang=\"de-DE\"", AzureSpeech.Ssml("Hallo", false, "de-DE-KatjaNeural"));
        Assert.NotEqual(new EdgeSpeech("en-US-JennyNeural").CacheIdentity, new EdgeSpeech("de-DE-KatjaNeural").CacheIdentity);
        var keys = new Telegram.Bot.Types.ReplyMarkups.InlineKeyboardMarkup(
            Telegram.Bot.Types.ReplyMarkups.InlineKeyboardButton.WithCallbackData("Reveal answer", "reveal:abc"));
        Ui.Keys(keys, true);
        Assert.Equal("نمایش پاسخ", keys.InlineKeyboard.Single().Single().Text);
        Assert.Equal("reveal:abc", keys.InlineKeyboard.Single().Single().CallbackData);
    }

    private sealed class FakeTelegram : HttpMessageHandler
    {
        public bool Permit { get; set; }
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Bodies.Add(body);
            if (request.Content?.Headers.ContentType?.MediaType == "application/json")
            {
                using var json = JsonDocument.Parse(body);
                if (json.RootElement.TryGetProperty("text", out var text)) Bodies.Add(text.GetString()!);
            }
            return new HttpResponseMessage(Permit ? HttpStatusCode.OK : HttpStatusCode.Forbidden)
            {
                Content = new StringContent(Permit
                    ? (request.RequestUri!.AbsolutePath.EndsWith("setMyCommands", StringComparison.OrdinalIgnoreCase)
                        ? "{\"ok\":true,\"result\":true}"
                        : "{\"ok\":true,\"result\":{\"message_id\":1,\"date\":1700000000,\"chat\":{\"id\":101,\"type\":\"private\"}}}")
                    : "{\"ok\":false,\"error_code\":403,\"description\":\"Forbidden: bot cannot initiate conversation\"}", Encoding.UTF8, "application/json")
            };
        }
    }
}
