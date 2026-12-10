using DeutschTrainer.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types;

namespace DeutschTrainer.Bot;

public sealed class TrainerWorker(IServiceScopeFactory scopes, TelegramBotClient bot, ISpeech speech,
    Settings config, TimeProvider clock, ILogger<TrainerWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TrainerDb>();
            await db.Database.EnsureCreatedAsync(ct);
            await db.EnsureRetrySchemaAsync(ct);
            await db.UpgradeCourses(ct);
            foreach (var existing in await db.Learners.AsNoTracking().ToListAsync(ct))
                if (config.Allowed.Contains(existing.Id) && existing.CourseId != config.Profile(existing.Id).CourseId)
                    throw new InvalidOperationException("Configured language conflicts with a saved learner assignment. Restore the original course.");
            // Additive schema upgrade for existing v0.1 databases created with EnsureCreated.
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS PromptMessages (LearnerId INTEGER NOT NULL PRIMARY KEY, MessageId INTEGER NOT NULL, HasAudio INTEGER NOT NULL, Slow INTEGER NOT NULL);", ct);
            await db.EnsureRetrySchemaAsync(ct);
            await db.EnsureAudioPreferenceSchemaAsync(ct);
            await db.EnsureSpeechCacheSchemaAsync(ct);
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
            // Explicit import via Telegram for user-created lessons; seed sample only once.
            if (!await db.Cards.AnyAsync(ct) && Directory.Exists(config.LessonDirectory))
                foreach (var file in Directory.EnumerateFiles(config.LessonDirectory, "*.json").Order())
                { await using var stream = File.OpenRead(file); await Lessons.ImportAsync(db, stream, ct); }
        }
        // A separate context prevents cached tracked entities bypassing course filters.
        await using (var seedScope = scopes.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TrainerDb>();
            db.SetScope("en-fa", null);
            string seed = Path.Combine(config.LessonDirectory, "en-fa", "curated-504.json");
            if (!File.Exists(seed) && config.Learners.Values.Any(p => p.CourseId == "en-fa"))
                throw new FileNotFoundException("English/Persian course seed is missing.");
            if (File.Exists(seed))
            {
                await using var stream = File.OpenRead(seed);
                await Lessons.ImportAsync(db, stream, ct);
            }
        }
        string botId;
        while (true)
        {
            try
            {
                var me = await bot.GetMe(cancellationToken: ct);
                await bot.DeleteWebhook(dropPendingUpdates: false, cancellationToken: ct);
                botId = me.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning("Telegram startup failed ({Type}); check credentials/network.", e.GetType().Name); await Task.Delay(TimeSpan.FromSeconds(10), ct); }
        }
        // The custom reply keyboard and the native slash-command menu are independent.
        try
        {
            await bot.SetMyCommands(new BotCommand[]
            {
                new("again", "Repeat today’s cards"), new("start", "Open the main menu"), new("review", "Start or resume review"),
                new("progress", "Learning progress and charts"), new("settings", "Preferences and audio speed"),
                new("mode", "Choose learning type"), new("stop", "Pause current review"),
                new("menu", "Open the main menu"), new("reminder", "Set daily reminder"),
                new("timezone", "Set your time zone"), new("import", "Import lesson JSON"),
                new("sample", "Download lesson JSON sample"), new("export", "Export progress"), new("help", "Help and commands"),
                new("whoami", "Show your Telegram ID"), new("stats", "Progress (alias)")
            }, cancellationToken: ct);
            await bot.SetChatMenuButton(menuButton: new MenuButtonCommands(), cancellationToken: ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { log.LogWarning("Command menu registration failed ({Type}); verify Telegram configuration.", e.GetType().Name); }
        // Remove any old custom reply keyboard before processing study updates.
        await SendStartupMenus(ct);
        log.LogInformation("Deutsch Trainer is ready.");
        int? offset = null;
        var nextReminderCheck = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await bot.GetUpdates(offset: offset, timeout: 20, allowedUpdates: [UpdateType.Message, UpdateType.CallbackQuery], cancellationToken: ct);
                foreach (var update in updates)
                {
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var db = scope.ServiceProvider.GetRequiredService<TrainerDb>();
                        long? learnerId = update.CallbackQuery?.From.Id ?? update.Message?.From?.Id;
                        if (learnerId is long uid && config.Allowed.Contains(uid)) db.SetScope(config.Profile(uid).CourseId, uid);
                        var learnerSpeech = learnerId is long lid ? config.SpeechFor(lid) : speech;
                        var handler = new BotHandler(bot, config, db, new Study(db, clock), new AudioService(db, learnerSpeech, new TelegramAudio(bot, learnerId is long audioId && config.Profile(audioId).CourseId == "en-fa" ? "English" : "German"), botId, message => log.LogInformation("Audio: {Status}", message)));
                        await handler.Handle(update, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception e) { log.LogWarning("Update {Update} failed ({Type}); use /review to resume.", update.Id, e.GetType().Name); }
                    offset = update.Id + 1;
                }
                if (clock.GetUtcNow().UtcDateTime >= nextReminderCheck)
                {
                    nextReminderCheck = clock.GetUtcNow().UtcDateTime.AddSeconds(30);
                    await SendReminders(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning("Polling failed ({Type}); retrying.", e.GetType().Name); await Task.Delay(TimeSpan.FromSeconds(5), ct); }
        }
    }
    private async Task SendStartupMenus(CancellationToken ct)
    {
        foreach (long id in config.Allowed)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TrainerDb>();
                db.SetScope(config.Profile(id).CourseId, id);
                var u = await new Study(db, clock).GetLearner(id, config.Zone, config.Reminder, ct);
                if (!u.Onboarded) await Onboarding.Send(bot, config, db, u, ct);
                else await BotHandler.SendMenu(bot, id, ct, profile: config.Profile(id));
                if (config.Profile(id).CourseId == "en-fa")
                    await bot.SetMyCommands(Ui.PersianCommands, scope: new BotCommandScopeChat { ChatId = id }, cancellationToken: ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { log.LogWarning("Startup onboarding unavailable ({Type}); learner can use /start.", e.GetType().Name); }
        }
    }

    private async Task SendReminders(CancellationToken ct)
    {
        foreach (long id in config.Allowed)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TrainerDb>();
            db.SetScope(config.Profile(id).CourseId, id);
            var study = new Study(db, clock); var now = study.Now;
            var u = await db.Learners.FindAsync([id], ct);
            if (u == null || !u.Onboarded || !Study.ReminderDue(u, now)) continue;
            try
            {
                var stats = await study.Stats(u, ct);
                string text = u.CourseId == "en-fa"
                    ? $"زمان تمرین انگلیسی!\n{stats.Due} کارت برای مرور و {stats.PendingRetries} کارت برای تکرار. /review"
                    : $"🇩🇪 Zeit für Deutsch!\n{stats.Due} reviews due · {stats.PendingRetries} cards to retry. Use /review to practice.";
                await bot.SendMessage(u.Id, text, cancellationToken: ct);
                u.LastReminderDate = Study.LocalDate(u, now); await db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { log.LogWarning("Reminder failed ({Type}).", e.GetType().Name); }
        }
    }
}
