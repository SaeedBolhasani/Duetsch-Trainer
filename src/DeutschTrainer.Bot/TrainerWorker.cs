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
                new("start", "Open the main menu"), new("review", "Start or resume review"),
                new("progress", "Learning progress and charts"), new("settings", "Preferences and audio speed"),
                new("mode", "Choose learning type"), new("stop", "Pause current review"),
                new("menu", "Open the main menu"), new("reminder", "Set daily reminder"),
                new("timezone", "Set your time zone"), new("import", "Import lesson JSON"),
                new("export", "Export progress"), new("help", "Help and commands"),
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
                        var handler = new BotHandler(bot, config, db, new Study(db, clock), new AudioService(db, speech, new TelegramAudio(bot), botId, message => log.LogInformation("Audio: {Status}", message)));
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
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrainerDb>();
        var ids = await db.Learners.AsNoTracking().Select(u => u.Id).ToListAsync(ct);
        foreach (long id in ids.Where(config.Allowed.Contains))
        {
            try { await BotHandler.SendMenu(bot, id, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { log.LogWarning("Startup keyboard removal failed ({Type}); /start can remove it.", e.GetType().Name); }
        }
    }

    private async Task SendReminders(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TrainerDb>();
        var study = new Study(db, clock); var now = study.Now;
        foreach (var u in await db.Learners.ToListAsync(ct))
        {
            if (!config.Allowed.Contains(u.Id) || !Study.ReminderDue(u, now)) continue;
            try
            {
                var stats = await study.Stats(u, ct);
                await bot.SendMessage(u.Id, $"🇩🇪 Zeit für Deutsch!\n{stats.Due} reviews due · {stats.PendingRetries} cards to retry. Use /review to practice.", cancellationToken: ct);
                u.LastReminderDate = Study.LocalDate(u, now); await db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { log.LogWarning("Reminder failed ({Type}).", e.GetType().Name); }
        }
    }
}
