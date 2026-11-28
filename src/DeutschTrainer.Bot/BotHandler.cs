using System.Globalization;
using System.Text.Json;
using DeutschTrainer.Core;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace DeutschTrainer.Bot;

public sealed class BotHandler(TelegramBotClient bot, Settings cfg, TrainerDb db, Study study, AudioService audio)
{
    private static InlineKeyboardButton Button(string title, string action, string token) => InlineKeyboardButton.WithCallbackData(title, $"{action}:{token}");
    private Task<Message> Text(long id, string text, CancellationToken ct, InlineKeyboardMarkup? keys = null) =>
        bot.SendMessage(id, text, replyMarkup: keys, cancellationToken: ct);
    public async Task Handle(Update update, CancellationToken ct)
    {
        if (update.CallbackQuery is { } q)
        {
            if (!cfg.Allowed.Contains(q.From.Id) || q.Message?.Chat.Type != ChatType.Private) { await bot.AnswerCallbackQuery(q.Id, "Private bot.", cancellationToken: ct); return; }
            var u = await study.GetLearner(q.From.Id, cfg.Zone, cfg.Reminder, ct);
            var parts = q.Data?.Split(':') ?? [];
            if (parts.Length != 2 || parts[1] != u.PromptToken || u.ActiveCardId == null)
            { await bot.AnswerCallbackQuery(q.Id, "This card is no longer active. Use /review.", cancellationToken: ct); return; }
            await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
            var c = await db.Cards.FindAsync([u.ActiveCardId], ct); if (c == null) return;
            switch (parts[0])
            {
                case "reveal": await Reveal(u, c, ct); break;
                case "normal": case "slow":
                    if (u.Revealed || u.ActiveMode != Exercise.Speaking) await Play(u.Id, c.German, parts[0] == "slow", ct);
                    break;
                case "1": case "2": case "3": case "4":
                    var p = await study.Rate(u, parts[1], (Rating)int.Parse(parts[0]), ct);
                    if (p != null)
                    {
                        var local = Study.LocalNow(u, DateTime.SpecifyKind(p.DueUtc, DateTimeKind.Utc));
                        await Text(u.Id, $"Saved. Next review: {local:ddd, dd MMM HH:mm}.", ct);
                        await Next(u, ct);
                    }
                    break;
            }
            return;
        }
        if (update.Message is not { } m || m.Chat.Type != ChatType.Private || m.From == null) return;
        long id = m.From.Id;
        if (m.Text?.Trim() == "/whoami") { await Text(id, $"Your Telegram user ID: {id}", ct); return; }
        if (!cfg.Allowed.Contains(id)) { await Text(id, "Private bot. Use /whoami to find your ID.", ct); return; }
        var user = await study.GetLearner(id, cfg.Zone, cfg.Reminder, ct);
        if (m.Document is { } doc)
        {
            if (doc.FileName?.EndsWith(".json", StringComparison.OrdinalIgnoreCase) != true || doc.FileSize is null or > 2_000_000)
            { await Text(id, "Send a lesson JSON file (maximum 2 MB).", ct); return; }
            try
            {
                var file = await bot.GetFile(doc.FileId, ct);
                using var stream = new MemoryStream();
                await bot.DownloadFile(file.FilePath!, stream, ct);
                if (stream.Length > 2_000_000) throw new InvalidDataException("File is too large.");
                stream.Position = 0;
                int count = await Lessons.ImportAsync(db, stream, ct);
                await Text(id, $"Imported {count} cards. Existing progress preserved. /review", ct);
            }
            catch (Exception e) when (e is JsonException or InvalidDataException) { await Text(id, "Invalid lesson: " + e.Message[..Math.Min(500, e.Message.Length)], ct); }
            return;
        }
        if (m.Voice != null && user.ActiveCardId != null && user.ActiveMode == Exercise.Speaking)
        {
            var c = await db.Cards.FindAsync([user.ActiveCardId], ct);
            if (c != null) { await Text(id, "Recording received. Compare your own voice with the reference; self-rate after revealing. No automatic scoring.", ct); await Reveal(user, c, ct); }
            return;
        }
        string[] args = (m.Text ?? "").Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0) return;
        string command = args[0].Split('@')[0].ToLowerInvariant();
        string arg = args.Length > 1 ? args[1].Trim() : "";
        switch (command)
        {
            case "/start": case "/help":
                await Text(id, "🇩🇪 Deutsch Trainer\n/review — start or resume\n/mode mixed|reading|listening|speaking\n/stats — progress\n/reminder HH:mm|off\n/timezone Europe/Berlin\n/import — send lesson JSON\n/export — progress JSON\n/stop — pause the current prompt\n/whoami — your ID", ct); break;
            case "/review": await Next(user, ct); break;
            case "/stop": Study.Clear(user); await db.SaveChangesAsync(ct); await Text(id, "Paused. /review to resume.", ct); break;
            case "/mode":
                if (arg.Equals("mixed", StringComparison.OrdinalIgnoreCase)) user.PreferredMode = null;
                else if (Enum.TryParse<Exercise>(arg, true, out var mode) && Enum.IsDefined(mode) && !int.TryParse(arg, out _)) user.PreferredMode = mode;
                else { await Text(id, "Use /mode mixed, reading, listening or speaking.", ct); break; }
                Study.Clear(user); await db.SaveChangesAsync(ct); await Text(id, "Mode updated. /review", ct); break;
            case "/stats":
                var s = await study.Stats(user, ct);
                await Text(id, $"📊 Progress\nIntroduced: {s.Learned}/{s.Cards}\nDue now: {s.Due}\nToday's reviews: {s.TodayReviews}\nNew today: {s.TodayNew}\nAgain today: {s.Again}\nStreak: {s.Streak} days", ct); break;
            case "/reminder":
                if (arg.Equals("off", StringComparison.OrdinalIgnoreCase)) user.ReminderMinute = null;
                else if (TimeOnly.TryParseExact(arg, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) user.ReminderMinute = time.Hour * 60 + time.Minute;
                else { await Text(id, "Use /reminder 18:00 or /reminder off.", ct); break; }
                await db.SaveChangesAsync(ct); await Text(id, $"Reminder updated ({user.TimeZone}).", ct); break;
            case "/timezone":
                try { _ = TimeZoneInfo.FindSystemTimeZoneById(arg); user.TimeZone = arg; await db.SaveChangesAsync(ct); await Text(id, $"Time zone: {arg}", ct); }
                catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { await Text(id, "Use an IANA time zone, e.g. Europe/Berlin or Asia/Tehran.", ct); }
                break;
            case "/import": await Text(id, "Attach a version 1 lesson JSON file. See lessons/day-01.json in the project.", ct); break;
            case "/export":
                var progress = await db.Progress.AsNoTracking().Where(p => p.LearnerId == id).ToListAsync(ct);
                var reviews = await db.Reviews.AsNoTracking().Where(r => r.LearnerId == id).OrderBy(r => r.ReviewedUtc).ToListAsync(ct);
                var cards = await db.Cards.AsNoTracking().Where(c => db.Progress.Any(p => p.LearnerId == id && p.CardId == c.Id)).ToListAsync(ct);
                using (var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, scheduler = "FSRS-6", exportedUtc = study.Now, user.TimeZone, progress, reviews, cards }, Lessons.Json)))
                    await bot.SendDocument(id, InputFile.FromStream(stream, "deutsch-progress.json"), cancellationToken: ct);
                break;
            default: await Text(id, "Use /help or /review. In speaking mode you can send a voice message before revealing.", ct); break;
        }
    }
    private async Task Next(Learner u, CancellationToken ct)
    {
        var c = await study.Next(u, cfg.Sentences, cfg.Words, ct);
        if (c == null) { await Text(u.Id, "✅ All available reviews and today's new-card allowance are complete. Use /stats; come back when more are due.", ct); return; }
        if (u.Revealed) { await Reveal(u, c, ct); return; }
        string token = u.PromptToken!;
        var reveal = new[] { Button("Reveal answer", "reveal", token) };
        if (u.ActiveMode == Exercise.Listening)
        {
            await Text(u.Id, "🎧 Listening — listen and recall the meaning before revealing.", ct,
                new InlineKeyboardMarkup(new[] { new[] { Button("Normal", "normal", token), Button("Slow", "slow", token) }, reveal }));
            await Play(u.Id, c.German, false, ct);
        }
        else if (u.ActiveMode == Exercise.Speaking)
            await Text(u.Id, "🗣 Speaking — say this in German. You can record a voice message or reveal when ready.\n\n" + c.Meaning, ct, new InlineKeyboardMarkup(new[] { reveal }));
        else
            await Text(u.Id, "📖 Reading — read aloud, then recall the meaning.\n\n" + c.German, ct, new InlineKeyboardMarkup(new[] { reveal }));
    }
    private async Task Reveal(Learner u, Card c, CancellationToken ct)
    {
        string token = u.PromptToken!;
        var text = $"🇩🇪 {c.German}\n🇬🇧 {c.Meaning}";
        if (!string.IsNullOrWhiteSpace(c.Tip)) text += "\n\n💡 " + c.Tip;
        if (!string.IsNullOrWhiteSpace(c.Pattern)) text += "\nPattern: " + c.Pattern;
        if (!string.IsNullOrWhiteSpace(c.Examples)) text += "\nExamples:\n" + c.Examples;
        text += "\n\nHow well did you recall it?";
        var keys = new InlineKeyboardMarkup(new[] {
            new[] { Button("🔊 Normal", "normal", token), Button("🐢 Slow", "slow", token) },
            new[] { Button("Again", "1", token), Button("Hard", "2", token) },
            new[] { Button("Good", "3", token), Button("Easy", "4", token) } });
        await Text(u.Id, text, ct, keys);
        u.Revealed = true; await db.SaveChangesAsync(ct);
    }
    private async Task Play(long id, string text, bool slow, CancellationToken ct)
    {
        try { await audio.Send(id, text, slow, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { await Text(id, "Audio unavailable. Retry the audio button later, or switch to /mode reading.", ct); }
    }
}
