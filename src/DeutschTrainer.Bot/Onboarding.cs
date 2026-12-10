using System.Text.Json;
using DeutschTrainer.Core;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace DeutschTrainer.Bot;

public static class Onboarding
{
    public static Lesson Sample(string course) => new(2, "my-lesson-001", "My original lesson",
        [new("word-001", CardKind.Vocabulary, null, course == "en-fa" ? "فرصت" : "opportunity",
            Tip: course == "en-fa" ? "برای یک موقعیت مناسب از این واژه استفاده کن." : "A feminine noun.",
            Examples: course == "en-fa" ? ["This is a good opportunity. — این فرصت خوبی است."] : ["Das ist eine gute Gelegenheit."],
            TargetText: course == "en-fa" ? "opportunity" : "die Gelegenheit")], course);

    public static async Task SendSample(TelegramBotClient bot, long id, string course, CancellationToken ct)
    {
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(Sample(course), Lessons.Json));
        string instructions = course == "en-fa"
            ? "این فایل را به ChatGPT بده و بگو: با همین ساختار JSON نسخهٔ ۲ و courseId برابر en-fa، درس تازه با واژه یا جملهٔ انگلیسی در targetText، معنی فارسی در meaning و توضیح و مثال فارسی بساز. شناسه‌های تازه و یکتا بده؛ schemaVersion، courseId و نام فیلدها را تغییر نده. فقط فایل JSON بده. سپس فایل را همین‌جا بفرست."
            : "Give this file to ChatGPT. Ask for original German/English cards using schemaVersion 2 and courseId de-en, German targetText and English meaning. Keep field names and use new unique IDs. Send the resulting JSON here.";
        await bot.SendDocument(id, InputFile.FromStream(stream, $"sample-{course}.json"), caption: instructions, cancellationToken: ct);
    }

    public static async Task Send(TelegramBotClient bot, Settings config, TrainerDb db, Learner u, CancellationToken ct)
    {
        var profile = config.Profile(u.Id);
        string greeting = profile.CourseId == "en-fa"
            ? $"سلام{(string.IsNullOrWhiteSpace(profile.DisplayName) ? "" : " " + profile.DisplayName + " جان")}! 🌷\nبه ربات یادگیری انگلیسی خوش آمدی!\n۵۰۴ واژهٔ منتخب با معنی فارسی آماده است. این مجموعه تألیفی است و نسخهٔ کتاب 504 Absolutely Essential Words نیست.\n\n/review — شروع یا ادامهٔ تمرین\n/progress — پیشرفت\n/settings — تنظیمات و سرعت صدا\n/mode — خواندن، شنیدن یا گفتن\n/sample — فایل نمونه برای ChatGPT\n/import — افزودن درس با فایل JSON\n/export — دریافت پیشرفت خودت\n/stop — توقف تمرین\n\nپس از نمایش پاسخ، میزان یادآوری را مشخص کن: یادم نبود، سخت، یادم بود یا آسان. کارت‌های سخت دوباره تکرار می‌شوند. زبان یادگیری برای حساب تو ثابت است. نمونهٔ زیر را به ChatGPT بده و فایل ساخته‌شده را اینجا بفرست."
            : "Welcome to Deutsch Trainer! Your German/English cards and progress are preserved. /review to practise, /settings for preferences, /progress for progress, /sample for a lesson template. Your learning language is fixed to your account.";
        await bot.SendMessage(u.Id, greeting, replyMarkup: new ReplyKeyboardRemove(), cancellationToken: ct);
        await SendSample(bot, u.Id, u.CourseId, ct);
        if (u.CourseId == "en-fa")
            await bot.SetMyCommands(Ui.PersianCommands, scope: new BotCommandScopeChat { ChatId = u.Id }, cancellationToken: ct);
        // If Telegram forbids starting a conversation, leave onboarding pending for /start.
        u.Onboarded = true;
        await db.SaveChangesAsync(ct);
    }
}
