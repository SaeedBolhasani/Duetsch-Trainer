using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace DeutschTrainer.Bot;

public static class Ui
{
    public static readonly BotCommand[] PersianCommands = [
        new("again", "تمرین دوبارهٔ کارت‌های امروز"), new("start", "شروع و راهنما"), new("review", "شروع یا ادامهٔ مرور"),
        new("progress", "پیشرفت یادگیری"), new("settings", "تنظیمات و سرعت صدا"),
        new("mode", "روش یادگیری"), new("sample", "دریافت نمونه برای ChatGPT"),
        new("import", "افزودن درس JSON"), new("export", "دریافت پیشرفت"),
        new("stop", "توقف تمرین"), new("help", "راهنما"),
        new("reminder", "تنظیم یادآور"), new("timezone", "منطقهٔ زمانی"), new("whoami", "شناسهٔ تلگرام")];
    // Translate presentation strings before combining them with learning content.
    private static readonly Dictionary<string, string> Fa = new()
    {
        ["This card is no longer active. Use /review."] = "این کارت دیگر فعال نیست. /review",
        ["Private bot."] = "این ربات خصوصی است.",
        ["Send a lesson JSON file (maximum 2 MB)."] = "فایل درس JSON را بفرست (حداکثر ۲ مگابایت).",
        ["Invalid lesson: "] = "فایل درس معتبر نیست: ",
        ["Imported "] = "تعداد کارت‌های افزوده‌شده: ",
        [" cards. Existing progress preserved. /review"] = "؛ پیشرفت قبلی حفظ شد. /review",
        ["⏸ Paused. /review to resume."] = "⏸ تمرین متوقف شد. ادامه: /review",
        ["Choose mixed, reading, listening or speaking."] = "یکی را انتخاب کن: mixed، reading، listening یا speaking.",
        ["Use /reminder 18:00 or /reminder off."] = "برای تنظیم: /reminder 18:00 و برای خاموش کردن: /reminder off",
        ["Reminder updated ("] = "یادآور ذخیره شد (",
        ["Time zone: "] = "منطقهٔ زمانی: ",
        ["Use an IANA time zone, e.g. Europe/Berlin or Asia/Tehran."] = "منطقهٔ زمانی معتبر بده؛ مثلاً Asia/Tehran",
        ["Attach a version 1 lesson JSON file. See lessons/day-01.json in the project."] = "نمونه را با /sample بگیر، به ChatGPT بده و فایل JSON ساخته‌شده را اینجا بفرست.",
        ["Use /help or /review. In speaking mode you can send a voice message before revealing."] = "از /help یا /review استفاده کن. در تمرین گفتن، پیش از نمایش پاسخ می‌توانی پیام صوتی بفرستی.",
        ["🎯 Learning type\nChoose one mode. Your selection applies to the next card."] = "🎯 روش یادگیری\nیک روش را انتخاب کن؛ از کارت بعدی اعمال می‌شود.",
        ["✅ All available reviews and today's new-card allowance are complete.\nUse /stats or come back when more are due."] = "✅ مرور و سهم کارت‌های تازهٔ امروز تمام شد.\nپیشرفت: /progress؛ برای تمرین بعدی دوباره برگرد.",
        ["🔁 Retry · Recall it again\n\n"] = "🔁 تکرار — دوباره به یاد بیاور\n\n",
        ["🎧 Listening recall\n\nListen and recall the meaning before revealing."] = "🎧 تمرین شنیدن\n\nگوش کن و پیش از نمایش پاسخ، معنی را به یاد بیاور.",
        ["🗣 Speaking recall\n\nSay this in German, or record a voice message.\n\n"] = "🗣 تمرین گفتن\n\nاین را به انگلیسی بگو یا پیام صوتی ضبط کن. تلفظت را با صدای مرجع مقایسه کن؛ نمره‌دهی خودکار نیست.\n\n",
        ["📖 Reading recall\n\n"] = "📖 تمرین خواندن\n\n",
        ["\n\nRead aloud and recall the meaning."] = "\n\nبلند بخوان و معنی را به یاد بیاور.",
        ["🇩🇪 "] = "🇬🇧 ", ["\n🇬🇧 "] = "\n🇮🇷 ",
        ["💡 Grammar"] = "💡 نکتهٔ آموزشی", ["🧩 Pattern"] = "🧩 ساختار", ["📝 Examples"] = "📝 مثال‌ها",
        ["How well did you recall it?"] = "چقدر خوب به یاد آوردی؟",
        ["…\n\nTap Full notes to read more."] = "…\n\nبرای ادامه، توضیحات کامل را بزن.",
        ["⚠ Audio unavailable. Tap Retry audio."] = "⚠ صدا در دسترس نیست؛ تلاش دوبارهٔ صدا را بزن.",
        ["🔊 Retry audio"] = "🔊 تلاش دوبارهٔ صدا", ["‹ Back to card"] = "‹ بازگشت به کارت",
        ["📋 Full notes"] = "📋 توضیحات کامل", ["Reveal answer"] = "نمایش پاسخ",
        ["🔁 Review again"] = "🔁 تمرین دوباره",
        ["Again"] = "یادم نبود", ["Hard"] = "سخت بود", ["Good"] = "یادم بود", ["Easy"] = "آسان بود",
        ["▶ Review"] = "▶ تمرین", ["‹ Back"] = "‹ بازگشت",
        ["Learning type ›"] = "روش یادگیری ›", ["Mixed"] = "ترکیبی", ["Reading"] = "خواندن",
        ["Listening"] = "شنیدن", ["Speaking"] = "گفتن", ["Normal"] = "عادی", ["Slow"] = "آهسته",
        ["7 days"] = "۷ روز", ["30 days"] = "۳۰ روز", ["Off"] = "خاموش",
        ["⚙ Settings"] = "⚙ تنظیمات", ["Learning type:"] = "روش یادگیری:",
        ["Audio speed:"] = "سرعت صدا:", ["Reminder:"] = "یادآور:", ["New cards/day:"] = "کارت تازه در روز:",
        [" sentences + "] = " جمله + ", [" words"] = " واژه",
        ["/reminder HH:mm or /reminder off"] = "/reminder HH:mm یا /reminder off"
    };
    public static string Text(string text, bool persian)
    {
        if (!persian) return text;
        // A single replacement pass avoids translating text introduced by another entry.
        return System.Text.RegularExpressions.Regex.Replace(text,
            string.Join("|", Fa.Keys.OrderByDescending(x => x.Length).Select(System.Text.RegularExpressions.Regex.Escape)),
            m => Fa[m.Value]);
    }
    public static InlineKeyboardMarkup? Keys(InlineKeyboardMarkup? keys, bool persian)
    {
        if (keys == null || !persian) return keys;
        foreach (var row in keys.InlineKeyboard)
            foreach (var button in row) button.Text = Text(button.Text, true);
        return keys;
    }
}
