using System.Globalization;
using System.Text.Json;
using DeutschTrainer.Core;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace DeutschTrainer.Bot;

public sealed class BotHandler(TelegramBotClient bot, Settings cfg, TrainerDb db, Study study, AudioService audio)
{
    private bool Persian => db.CourseScope == "en-fa";
    private string L(string text) => Ui.Text(text, Persian);
    private InlineKeyboardMarkup? K(InlineKeyboardMarkup? keys) => Ui.Keys(keys, Persian);
    private static InlineKeyboardButton Button(string title, string action, string token) => InlineKeyboardButton.WithCallbackData(title, $"{action}:{token}");
    private static InlineKeyboardMarkup ReviewButton() =>
        new(new[] { new[] { InlineKeyboardButton.WithCallbackData("▶ Review", "review") } });
    // Remove the legacy reply keyboard explicitly; the native slash menu stays available.
    internal static Task<Message> SendMenu(TelegramBotClient bot, long id, CancellationToken ct, bool help = false, LearnerProfile? profile = null) =>
        bot.SendMessage(id, profile?.CourseId == "en-fa"
            ? "🇬🇧 آموزش انگلیسی\n/review — تمرین\n/progress — پیشرفت\n/settings — تنظیمات\n/mode — روش یادگیری\n/again — تمرین دوبارهٔ کارت‌های امروز\n/sample — نمونه برای ChatGPT\n/import — افزودن درس\n/export — دریافت پیشرفت\n/stop — توقف\n/reminder HH:mm|off — یادآور\n/timezone Asia/Tehran — منطقهٔ زمانی\n/whoami — شناسه"
            : help
            ? "🇩🇪 Deutsch Trainer\n/review — start or resume\n/progress — learning progress\n/mode — learning type\n/settings — preferences and audio speed\n/again — repeat today’s cards\n/sample — download lesson template\n/import — send lesson JSON\n/export — progress JSON\n/stop — pause\n/whoami — your ID"
            : "🇩🇪 Deutsch Trainer · Use /review, /progress or /settings.",
            replyMarkup: new ReplyKeyboardRemove(), cancellationToken: ct);
    private static InlineKeyboardMarkup DashboardKeys(int days) => new(new[]
    {
        new[] { InlineKeyboardButton.WithCallbackData(days == 7 ? "✓ 7 days" : "7 days", "progress:7"),
                InlineKeyboardButton.WithCallbackData(days == 30 ? "✓ 30 days" : "30 days", "progress:30") },
        new[] { InlineKeyboardButton.WithCallbackData("▶ Review", "review"), InlineKeyboardButton.WithCallbackData("‹ Back", "back:menu") }
    });
    private static InlineKeyboardButton Choice(string label, string action, bool selected) =>
        InlineKeyboardButton.WithCallbackData((selected ? "◉  " : "○  ") + label, action);
    private static InlineKeyboardMarkup ModeKeys(Learner u, bool fromSettings) => new(new[]
    {
        new[] { Choice("Mixed", "mode:mixed:" + (fromSettings ? "settings" : "menu"), u.PreferredMode == null) },
        new[] { Choice("Reading", "mode:reading:" + (fromSettings ? "settings" : "menu"), u.PreferredMode == Exercise.Reading) },
        new[] { Choice("Listening", "mode:listening:" + (fromSettings ? "settings" : "menu"), u.PreferredMode == Exercise.Listening) },
        new[] { Choice("Speaking", "mode:speaking:" + (fromSettings ? "settings" : "menu"), u.PreferredMode == Exercise.Speaking) },
        new[] { InlineKeyboardButton.WithCallbackData("‹ Back", fromSettings ? "settings" : "back:menu") }
    });
    private static InlineKeyboardMarkup SettingsKeys(bool slow) => new(new[]
    {
        new[] { InlineKeyboardButton.WithCallbackData("Learning type ›", "mode:settings") },
        new[] { Choice("Normal", "speed:normal", !slow), Choice("Slow", "speed:slow", slow) },
        new[] { InlineKeyboardButton.WithCallbackData("‹ Back", "back:menu") }
    });
    private Task<Message> Text(long id, string text, CancellationToken ct, InlineKeyboardMarkup? keys = null) =>
        bot.SendMessage(id, L(text), replyMarkup: K(keys), cancellationToken: ct);
    public async Task Handle(Update update, CancellationToken ct)
    {
        long? sender = update.CallbackQuery?.From.Id ?? update.Message?.From?.Id;
        if (sender is long scopeId && cfg.Allowed.Contains(scopeId) &&
            (db.LearnerScope != scopeId || db.CourseScope != cfg.Profile(scopeId).CourseId))
            db.SetScope(cfg.Profile(scopeId).CourseId, scopeId);
        if (update.CallbackQuery is { } q)
        {
            if (!cfg.Allowed.Contains(q.From.Id) || q.Message?.Chat.Type != ChatType.Private) { await bot.AnswerCallbackQuery(q.Id, "Private bot.", cancellationToken: ct); return; }
            var u = await study.GetLearner(q.From.Id, cfg.Zone, cfg.Reminder, ct);
            // A start/resume action is not tied to a previous flashcard token.
            if (q.Data is "review" or "review_again")
            {
                await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
                if (q.Data == "review_again") await study.ReviewAgain(u, ct);
                var existing = await db.PromptMessages.FindAsync([u.Id], ct);
                // Reuse a tracked completion/paused message; a menu button starts a fresh visible card.
                await Next(u, ct, fresh: existing?.MessageId != q.Message!.Id);
                return;
            }
            if (q.Data is "progress:7" or "progress:30")
            {
                await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
                await ShowProgress(u, q.Data == "progress:30" ? 30 : 7, ct, q.Message);
                return;
            }
            // Navigation is independent of a flashcard token and must be dispatched first.
            if (q.Data is "back" or "back:menu" or "menu" or "home")
            {
                await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
                await SendMenu(bot, u.Id, ct, profile: cfg.Profile(u.Id));
                if (q.Message != null) await Retire(u.Id, q.Message.Id, ct);
                return;
            }
            if (q.Data is "settings" or "back:settings")
            {
                await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
                await ShowSettings(u, ct, q.Message);
                return;
            }
            if (q.Data is "speed:normal" or "speed:slow")
            {
                await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
                await study.SetAudioSpeed(u, q.Data == "speed:slow", ct);
                await ShowSettings(u, ct, q.Message);
                return;
            }
            if (q.Data is "mode:settings" or "mode:menu")
            {
                await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
                await ShowMode(u, q.Data == "mode:settings", ct, q.Message);
                return;
            }
            var modeParts = q.Data?.Split(':') ?? [];
            if (modeParts.Length is 2 or 3 && modeParts[0] == "mode" &&
                modeParts[1] is "mixed" or "reading" or "listening" or "speaking")
            {
                await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
                await SetMode(u, modeParts[1], ct);
                await ShowMode(u, modeParts.Length == 3 && modeParts[2] == "settings", ct, q.Message);
                return;
            }
            var parts = q.Data?.Split(':') ?? [];
            if (parts.Length != 2 || parts[1] != u.PromptToken || u.ActiveCardId == null)
            { await bot.AnswerCallbackQuery(q.Id, L("This card is no longer active. Use /review."), cancellationToken: ct); return; }
            var prompt = await db.PromptMessages.FindAsync([u.Id], ct);
            if (prompt != null && q.Message!.Id != prompt.MessageId)
            { await bot.AnswerCallbackQuery(q.Id, L("This card is no longer active. Use /review."), cancellationToken: ct); return; }
            // Recover the currently clicked card when upgrading from v0.1.
            if (prompt == null)
                await SavePrompt(u.Id, q.Message!.Id, q.Message.Audio != null, false, ct);
            await bot.AnswerCallbackQuery(q.Id, cancellationToken: ct);
            var c = await db.Cards.SingleOrDefaultAsync(c => c.Id == u.ActiveCardId, ct); if (c == null) return;
            switch (parts[0])
            {
                case "reveal": await Reveal(u, c, ct); break;
                case "details":
                    if (u.Revealed) await Present(u, c, await study.SlowAudio(u, ct), ct, fullNotes: true);
                    break;
                case "card": case "audio_retry":
                    await Present(u, c, await study.SlowAudio(u, ct), ct);
                    break;
                // Compatibility with cards sent before playback settings moved.
                case "normal": case "slow":
                    await study.SetAudioSpeed(u, parts[0] == "slow", ct);
                    await Present(u, c, await study.SlowAudio(u, ct), ct);
                    break;
                case "1": case "2": case "3": case "4":
                    var p = await study.Rate(u, parts[1], (Rating)int.Parse(parts[0]), ct);
                    if (p != null)
                    {
                        // Rate invalidates the previous token; replace the card, not the chat history.
                        await Next(u, ct);
                    }
                    break;
            }
            return;
        }
        if (update.Message is not { } m || m.Chat.Type != ChatType.Private || m.From == null) return;
        long id = m.From.Id;
        if (m.Text?.Trim() == "/whoami")
        {
            if (cfg.Allowed.Contains(id))
                await bot.SendMessage(id, (cfg.Profile(id).CourseId == "en-fa" ? $"شناسهٔ تلگرام تو: {id}" : $"Your Telegram user ID: {id}"), replyMarkup: new ReplyKeyboardRemove(), cancellationToken: ct);
            else await Text(id, (cfg.Profile(id).CourseId == "en-fa" ? $"شناسهٔ تلگرام تو: {id}" : $"Your Telegram user ID: {id}"), ct);
            return;
        }
        if (!cfg.Allowed.Contains(id)) { await Text(id, "Private bot. Use /whoami to find your ID.", ct); return; }
        var user = await study.GetLearner(id, cfg.Zone, cfg.Reminder, ct);
        if (!user.Onboarded)
        {
            await Onboarding.Send(bot, cfg, db, user, ct);
            if (m.Text?.Split('@')[0].Trim() == "/start") return;
        }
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
            catch (Exception e) when (e is JsonException or InvalidDataException) { await Text(id, Persian ? "فایل معتبر نیست یا با دورهٔ تو مطابقت ندارد. نمونهٔ درست: /sample" : "Invalid lesson: " + e.Message[..Math.Min(500, e.Message.Length)], ct); }
            return;
        }
        if (m.Voice != null && user.ActiveCardId != null && user.ActiveMode == Exercise.Speaking)
        {
            var c = await db.Cards.SingleOrDefaultAsync(c => c.Id == user.ActiveCardId, ct);
            if (c != null) await Reveal(user, c, ct);
            return;
        }
        var raw = (m.Text ?? "").Trim();
        var input = raw switch
        {
            "▶ Review" => "/review", "📊 Progress" => "/stats",
            "🎯 Practice mode" => "/mode", "⏸ Pause" => "/stop",
            "⚙ Settings" or "⚙️ Settings" => "/settings", "📖 Help" => "/help",
            "⬅ Back" or "⬅️ Back" or "🔙 Back" or "‹ Back" or "Back" => "/menu",
            var other => other
        };
        string[] args = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0) return;
        string command = args[0].Split('@')[0].ToLowerInvariant();
        string arg = args.Length > 1 ? args[1].Trim() : "";
        switch (command)
        {
            case "/start": case "/help":
            case "/menu":
                await SendMenu(bot, id, ct, help: true, profile: cfg.Profile(id)); break;
            // An explicit /review always brings the active card into view, even after a restart.
            case "/again": await study.ReviewAgain(user, ct); await Next(user, ct, fresh: true); break;
            case "/review": await Next(user, ct, fresh: true); break;
            case "/stop": Study.Clear(user); await db.SaveChangesAsync(ct); await PresentText(id, L("⏸ Paused. /review to resume."), ReviewButton(), ct); break;
            case "/mode":
                if (arg.Length != 0 && !await SetMode(user, arg, ct))
                    { await Text(id, "Choose mixed, reading, listening or speaking.", ct); break; }
                await ShowMode(user, false, ct);
                break;
            case "/stats": case "/progress":
                await ShowProgress(user, arg == "30" ? 30 : 7, ct); break;
            case "/settings":
                await ShowSettings(user, ct); break;
            case "/reminder":
                if (arg.Equals("off", StringComparison.OrdinalIgnoreCase)) user.ReminderMinute = null;
                else if (TimeOnly.TryParseExact(arg, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) user.ReminderMinute = time.Hour * 60 + time.Minute;
                else { await Text(id, "Use /reminder 18:00 or /reminder off.", ct); break; }
                await db.SaveChangesAsync(ct); await Text(id, $"Reminder updated ({user.TimeZone}).", ct); break;
            case "/timezone":
                try { _ = TimeZoneInfo.FindSystemTimeZoneById(arg); user.TimeZone = arg; await db.SaveChangesAsync(ct); await Text(id, $"Time zone: {arg}", ct); }
                catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { await Text(id, "Use an IANA time zone, e.g. Europe/Berlin or Asia/Tehran.", ct); }
                break;
            case "/sample": await Onboarding.SendSample(bot, id, user.CourseId, ct); break;
            case "/import": await Text(id, "Attach a version 1 lesson JSON file. See lessons/day-01.json in the project.", ct); break;
            case "/export":
                var progress = await db.Progress.AsNoTracking().Where(p => p.LearnerId == id).ToListAsync(ct);
                var reviews = await db.Reviews.AsNoTracking().Where(r => r.LearnerId == id).OrderBy(r => r.ReviewedUtc).ToListAsync(ct);
                var cards = await db.Cards.AsNoTracking().Where(c => db.Progress.Any(p => p.LearnerId == id && p.CardId == c.Id)).ToListAsync(ct);
                var retries = await db.RetryCards.AsNoTracking().Where(r => r.LearnerId == id).OrderBy(r => r.QueueOrder).ToListAsync(ct);
                using (var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 2, courseId = user.CourseId, scheduler = "FSRS-6", exportedUtc = study.Now, user.TimeZone, slowAudio = await study.SlowAudio(user, ct), progress, reviews, cards, retries }, Lessons.Json)))
                    await bot.SendDocument(id, InputFile.FromStream(stream, user.CourseId == "en-fa" ? "english-progress.json" : "deutsch-progress.json"), cancellationToken: ct);
                break;
            default:
                if (!raw.StartsWith('/'))
                    await SendMenu(bot, id, ct, profile: cfg.Profile(id));
                else await Text(id, "Use /help or /review. In speaking mode you can send a voice message before revealing.", ct);
                break;
        }
    }
    private async Task<bool> SetMode(Learner user, string arg, CancellationToken ct)
    {
        Exercise? selected;
        if (arg.Equals("mixed", StringComparison.OrdinalIgnoreCase)) selected = null;
        else if (Enum.TryParse<Exercise>(arg, true, out var mode) && Enum.IsDefined(mode) && !int.TryParse(arg, out _)) selected = mode;
        else return false;
        if (user.PreferredMode == selected) return true;
        user.PreferredMode = selected;
        // Keep the in-progress card and queue intact. The selected mode applies to
        // subsequent prompts, without accidentally rating or abandoning this card.
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task ShowMode(Learner user, bool fromSettings, CancellationToken ct, Message? previous = null) =>
        await ShowPanel(user.Id, "🎯 Learning type\nChoose one mode. Your selection applies to the next card.", ModeKeys(user, fromSettings), ct, previous);

    private async Task ShowSettings(Learner user, CancellationToken ct, Message? previous = null)
    {
        bool slow = await study.SlowAudio(user, ct);
        string reminder = user.ReminderMinute is int minute ? $"{minute / 60:00}:{minute % 60:00}" : "Off";
        await ShowPanel(user.Id, $"⚙ Settings\n\nLearning type: {user.PreferredMode?.ToString() ?? "Mixed"}\nAudio speed: {(slow ? "Slow" : "Normal")}\nReminder: {reminder}\nTime zone: {user.TimeZone}\nNew cards/day: {cfg.Sentences} sentences + {cfg.Words} words\n\n/reminder HH:mm or /reminder off\n/timezone Europe/Berlin", SettingsKeys(slow), ct, previous);
    }

    private async Task ShowPanel(long id, string text, InlineKeyboardMarkup keys, CancellationToken ct, Message? previous)
    {
        text = L(text); keys = K(keys)!;
        if (previous?.Text != null)
        {
            try { await bot.EditMessageText(id, previous.Id, text, replyMarkup: keys, cancellationToken: ct); return; }
            catch (ApiRequestException e) when (NotModified(e)) { return; }
            catch (ApiRequestException e) when (e.ErrorCode == 400) { }
        }
        var sent = await bot.SendMessage(id, text, replyMarkup: keys, cancellationToken: ct);
        if (previous != null && previous.Id != sent.Id) await Retire(id, previous.Id, ct);
    }

    private async Task ShowProgress(Learner user, int days, CancellationToken ct, Message? previous = null)
    {
        var data = await ProgressDashboard.Load(db, study, user, days, ct);
        var caption = DashboardRenderer.Summary(data);
        if (Persian)
        {
            var s = data.Summary;
            caption = $"📊 پیشرفت — {days} روز\nروزهای پیوسته: {s.Streak}\nمرور امروز: {s.TodayReviews}؛ تازه: {s.TodayNew}\nآموخته‌شده: {s.Learned}/{s.Cards}\nآمادهٔ مرور: {s.Due}؛ تکرار: {s.PendingRetries}\nواژگان: {data.Vocabulary.Introduced}/{data.Vocabulary.Total}\nجمله‌ها: {data.Sentences.Introduced}/{data.Sentences.Total}\nدر این دوره: {data.Ratings.Total} مرور\nیادم نبود: {data.Ratings.Again}؛ سخت: {data.Ratings.Hard}\nیادم بود: {data.Ratings.Good}؛ آسان: {data.Ratings.Easy}\nخواندن: {data.Reading}؛ شنیدن: {data.Listening}؛ گفتن: {data.Speaking}\nنمره‌ها ارزیابی خودت هستند؛ سنجش خودکار تسلط نیست.";
            await ShowPanel(user.Id, caption, DashboardKeys(days), ct, previous);
            return;
        }
        var keys = DashboardKeys(days);
        byte[]? png = null;
        try { png = await DashboardRenderer.Render(data, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* Progress remains usable if optional chart rendering fails. */ }
        if (png != null)
        {
            if (previous?.Photo != null)
            {
                using var editStream = new MemoryStream(png);
                try
                {
                    await bot.EditMessageMedia(user.Id, previous.Id,
                        new InputMediaPhoto(InputFile.FromStream(editStream, "progress.png")) { Caption = caption },
                        replyMarkup: keys, cancellationToken: ct);
                    return;
                }
                catch (ApiRequestException e) when (NotModified(e)) { return; }
                catch (ApiRequestException e) when (e.ErrorCode == 400) { }
            }
            using var stream = new MemoryStream(png);
            var message = await bot.SendPhoto(user.Id, InputFile.FromStream(stream, "progress.png"), caption: caption,
                replyMarkup: keys, cancellationToken: ct);
            if (previous != null && previous.Id != message.Id) await Retire(user.Id, previous.Id, ct);
            return;
        }
        if (previous != null && previous.Photo == null)
        {
            try { await bot.EditMessageText(user.Id, previous.Id, caption, replyMarkup: keys, cancellationToken: ct); return; }
            catch (ApiRequestException e) when (NotModified(e)) { return; }
            catch (ApiRequestException e) when (e.ErrorCode == 400) { }
        }
        var fallback = await Text(user.Id, caption, ct, keys);
        if (previous != null && previous.Id != fallback.Id) await Retire(user.Id, previous.Id, ct);
    }

    private async Task Next(Learner u, CancellationToken ct, bool fresh = false)
    {
        var c = await study.Next(u, cfg.Sentences, cfg.Words, ct);
        if (c == null)
        {
            await PresentText(u.Id, L("✅ All available reviews and today's new-card allowance are complete.\nUse /stats or come back when more are due."), new InlineKeyboardMarkup(new[] { new[] { InlineKeyboardButton.WithCallbackData(L("🔁 Review again"), "review_again") } }), ct, fresh);
            return;
        }
        await Present(u, c, await study.SlowAudio(u, ct), ct, fresh: fresh);
    }

    private async Task Reveal(Learner u, Card c, CancellationToken ct)
    {
        u.Revealed = true;
        await db.SaveChangesAsync(ct);
        await Present(u, c, await study.SlowAudio(u, ct), ct);
    }

    private string Answer(Card c)
    {
        var text = Persian ? $"🇬🇧 {c.German}\n🇮🇷 {c.Meaning}" : $"🇩🇪 {c.German}\n🇬🇧 {c.Meaning}";
        if (!string.IsNullOrWhiteSpace(c.Tip)) text += L("\n\n💡 Grammar\n") + c.Tip;
        if (!string.IsNullOrWhiteSpace(c.Pattern)) text += L("\n\n🧩 Pattern\n") + c.Pattern;
        if (!string.IsNullOrWhiteSpace(c.Examples)) text += L("\n\n📝 Examples\n") + c.Examples;
        return text + L("\n\nHow well did you recall it?");
    }

    private string Caption(string text)
    {
        // Telegram audio captions allow 1024 characters. Keep a margin for Unicode.
        if (text.Length <= 1000) return text;
        int end = 970;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + L("…\n\nTap Full notes to read more.");
    }

    private async Task Present(Learner u, Card c, bool slow, CancellationToken ct, bool fullNotes = false, bool fresh = false)
    {
        var token = u.PromptToken!;
        bool retry = await db.RetryCards.AnyAsync(r => r.LearnerId == u.Id && r.CardId == c.Id, ct);
        string prefix = retry ? L("🔁 Retry · Recall it again\n\n") : "";
        string text;
        var rows = new List<InlineKeyboardButton[]>();
        if (u.Revealed)
        {
            text = prefix + Answer(c);
            if (fullNotes)
                rows.Add([Button("‹ Back to card", "card", token)]);
            if (text.Length > 1000 && !fullNotes)
                rows.Add([Button("📋 Full notes", "details", token)]);
            rows.Add([Button("Again", "1", token), Button("Hard", "2", token)]);
            rows.Add([Button("Good", "3", token), Button("Easy", "4", token)]);
        }
        else
        {
            text = prefix + (u.ActiveMode switch
            {
                Exercise.Listening => L("🎧 Listening recall\n\nListen and recall the meaning before revealing."),
                Exercise.Speaking => L("🗣 Speaking recall\n\nSay this in German, or record a voice message.\n\n") + c.Meaning,
                _ => L("📖 Reading recall\n\n") + c.German + L("\n\nRead aloud and recall the meaning.")
            });
            rows.Add([Button("Reveal answer", "reveal", token)]);
        }
        rows.Add([InlineKeyboardButton.WithCallbackData("‹ Back", "back:menu")]);
        var keys = K(new InlineKeyboardMarkup(rows))!;
        if (fullNotes || (!u.Revealed && u.ActiveMode == Exercise.Speaking))
        {
            await PresentText(u.Id, text, keys, ct, fresh);
            return;
        }

        try
        {
            await PresentAudio(u.Id, c.German, slow, Caption(text), keys, ct, fresh);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // Preserve the prompt and its no-spoiler behavior when TTS is down.
            rows.Insert(0, [Button("🔊 Retry audio", "audio_retry", token)]);
            await PresentText(u.Id, text + L("\n\n⚠ Audio unavailable. Tap Retry audio."), new InlineKeyboardMarkup(rows), ct, fresh);
        }
    }

    private static bool NotModified(ApiRequestException e) =>
        e.ErrorCode == 400 && e.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase);

    private static bool InvalidFile(ApiRequestException e) =>
        e.ErrorCode == 400 && (e.Message.Contains("file identifier", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("file_id", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("file reference", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("FILE_REFERENCE", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("wrong remote file", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("wrong file identifier", StringComparison.OrdinalIgnoreCase));

    // Telegram has no general GetMessage endpoint. An edit is the existence check.
    // Any other Bad Request from the edit path may be a missing, stale or incompatible
    // message. Retry once by creating a replacement instead of silently losing the card.
    private static bool CannotEdit(ApiRequestException e) =>
        e.ErrorCode == 400 && !NotModified(e) && !InvalidFile(e);

    private async Task SavePrompt(long id, int messageId, bool hasAudio, bool slow, CancellationToken ct)
    {
        var row = await db.PromptMessages.FindAsync([id], ct);
        if (row == null)
        {
            row = new PromptMessage { LearnerId = id };
            db.PromptMessages.Add(row);
        }
        row.MessageId = messageId;
        row.HasAudio = hasAudio;
        row.Slow = slow;
        await db.SaveChangesAsync(ct);
    }

    private async Task Retire(long id, int oldId, CancellationToken ct)
    {
        try { await bot.DeleteMessage(id, oldId, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // A replacement has already been saved. Cleanup is best-effort: failure
            // to remove an old message must not interrupt the active review.
            try { await bot.EditMessageReplyMarkup(id, oldId, replyMarkup: null, cancellationToken: ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
    }

    private async Task PresentText(long id, string text, InlineKeyboardMarkup? keys, CancellationToken ct, bool fresh = false)
    {
        keys = K(keys);
        var previous = await db.PromptMessages.FindAsync([id], ct);
        if (!fresh && previous is { HasAudio: false, MessageId: > 0 })
        {
            try
            {
                await bot.EditMessageText(id, previous.MessageId, text, replyMarkup: keys, cancellationToken: ct);
                return;
            }
            catch (ApiRequestException e) when (NotModified(e)) { return; }
            catch (ApiRequestException e) when (CannotEdit(e)) { }
        }
        int? oldId = previous?.MessageId;
        var message = await bot.SendMessage(id, text, replyMarkup: K(keys), cancellationToken: ct);
        await SavePrompt(id, message.Id, false, false, ct);
        if (oldId is > 0 && oldId != message.Id) await Retire(id, oldId.Value, ct);
    }

    private async Task PresentAudio(long id, string german, bool slow, string caption, InlineKeyboardMarkup keys, CancellationToken ct, bool fresh = false)
    {
        var previous = await db.PromptMessages.FindAsync([id], ct);
        int? oldId = previous?.MessageId;
        bool canEdit = !fresh && previous is { HasAudio: true, MessageId: > 0 };
        string title = Persian ? (slow ? "انگلیسی · آهسته" : "انگلیسی · عادی") : (slow ? "German · slow" : "German · normal");

        async Task<string> Deliver(Func<InputFile> makeFile, string? cachedId, CancellationToken token)
        {
            Message message;
            if (canEdit && oldId is int editId)
            {
                try
                {
                    message = await bot.EditMessageMedia(id, editId,
                        new InputMediaAudio(makeFile()) { Caption = caption, Title = title, Performer = "Deutsch Trainer" },
                        replyMarkup: keys, cancellationToken: token);
                    await SavePrompt(id, message.Id, true, slow, token);
                    return message.Audio!.FileId;
                }
                catch (ApiRequestException e) when (NotModified(e) && cachedId != null)
                {
                    await SavePrompt(id, editId, true, slow, token);
                    return cachedId;
                }
                // A media edit may reject a file ID that is still valid for sending.
                // Retry SendAudio with exactly the same ID before invalidating the cache.
                catch (ApiRequestException e) when (e.ErrorCode == 400) { canEdit = false; }
            }
            message = await bot.SendAudio(id, makeFile(), caption: caption, title: title,
                performer: "Deutsch Trainer", replyMarkup: keys, cancellationToken: token);
            await SavePrompt(id, message.Id, true, slow, token);
            if (oldId is > 0 && oldId != message.Id) await Retire(id, oldId.Value, token);
            return message.Audio!.FileId;
        }

        await audio.Send(german, slow, async (cachedId, token) =>
        {
            try { return await Deliver(() => InputFile.FromFileId(cachedId), cachedId, token); }
            catch (ApiRequestException e) when (InvalidFile(e)) { return null; }
        }, async (bytes, token) =>
        {
            // Each attempt gets an independent stream; Telegram may consume/dispose
            // the original upload while discovering that its target was deleted.
            var streams = new List<MemoryStream>();
            try
            {
                return await Deliver(() =>
                {
                    var attempt = new MemoryStream(bytes);
                    streams.Add(attempt);
                    return InputFile.FromStream(attempt, "reference.mp3");
                }, null, token);
            }
            finally { foreach (var attempt in streams) attempt.Dispose(); }
        }, ct);
    }
}
