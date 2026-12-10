using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DeutschTrainer.Bot;

public sealed record Settings(string Token, HashSet<long> Allowed, string Database, string Region, string SpeechKey,
    string Voice, string Zone, int Reminder, int Sentences, int Words, string LessonDirectory, string SpeechProvider)
{
    private static readonly HttpClient SpeechHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    public Dictionary<long, LearnerProfile> Learners { get; init; } = [];
    public LearnerProfile Profile(long id) => Learners.GetValueOrDefault(id) ?? new("de-en", "");
    public DeutschTrainer.Core.ISpeech SpeechFor(long id) => SpeechProvider == "edge"
        ? new DeutschTrainer.Core.EdgeSpeech(Profile(id).CourseId == "en-fa" ? "en-US-JennyNeural" : Voice)
        : new DeutschTrainer.Core.AzureSpeech(SpeechHttp, Region, SpeechKey,
            Profile(id).CourseId == "en-fa" ? "en-US-JennyNeural" : Voice);
    public static Settings Load()
    {
        string Env(string name, string fallback = "") => Environment.GetEnvironmentVariable(name) ?? fallback;
        string token = Env("TELEGRAM_BOT_TOKEN");
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Set TELEGRAM_BOT_TOKEN.");
        var allowed = Env("TELEGRAM_ALLOWED_USER_IDS").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToHashSet();
        string privatePath = Env("TRAINER_LEARNERS_FILE", ".private/learners.json");
        if (!string.IsNullOrEmpty(Env("TRAINER_LEARNERS_FILE")) && !File.Exists(privatePath))
            throw new InvalidOperationException("Configured private learner file is missing.");
        var profiles = File.Exists(privatePath)
            ? JsonSerializer.Deserialize<Dictionary<long, LearnerProfile>>(File.ReadAllText(privatePath), new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidOperationException("Empty learner configuration.")
            : new Dictionary<long, LearnerProfile>();
        if (profiles.Any(p => p.Key <= 0 || p.Value == null || p.Value.CourseId is not ("de-en" or "en-fa") || p.Value.DisplayName?.Length > 80))
            throw new InvalidOperationException("Invalid private learner configuration.");
        allowed.UnionWith(profiles.Keys);
        if (allowed.Count == 0 || allowed.Any(x => x <= 0)) throw new InvalidOperationException("Set TELEGRAM_ALLOWED_USER_IDS to numeric IDs.");
        string provider = Env("TRAINER_SPEECH_PROVIDER", "edge").Trim().ToLowerInvariant();
        if (provider is not ("edge" or "azure")) throw new InvalidOperationException("TRAINER_SPEECH_PROVIDER must be edge or azure.");
        string region = Env("AZURE_SPEECH_REGION", "westeurope");
        if (provider == "azure" && !Regex.IsMatch(region, "^[a-z0-9]+$")) throw new InvalidOperationException("Invalid Speech region.");
        string zone = Env("TRAINER_TIMEZONE", "Asia/Tehran"); _ = TimeZoneInfo.FindSystemTimeZoneById(zone);
        int Limit(string name, string fallback) { int n = int.Parse(Env(name, fallback), CultureInfo.InvariantCulture); return n is >= 0 and <= 100 ? n : throw new InvalidOperationException($"Invalid {name}."); }
        var time = TimeOnly.ParseExact(Env("TRAINER_REMINDER", "18:00"), "HH:mm", CultureInfo.InvariantCulture);
        string voice = provider == "edge" ? Env("TRAINER_SPEECH_VOICE", "de-DE-KatjaNeural") : Env("AZURE_SPEECH_VOICE", "de-DE-KatjaNeural");
        return new(token, allowed, Env("TRAINER_DB", "data/trainer.db"), region, Env("AZURE_SPEECH_KEY"), voice,
            zone, time.Hour * 60 + time.Minute, Limit("TRAINER_NEW_SENTENCES", "10"), Limit("TRAINER_NEW_WORDS", "5"), Env("TRAINER_LESSONS", "lessons"), provider) { Learners = profiles };
    }
}

public sealed record LearnerProfile(string CourseId, string DisplayName);
