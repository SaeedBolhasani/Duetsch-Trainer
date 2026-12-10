using Microsoft.EntityFrameworkCore;

namespace DeutschTrainer.Core;

public enum CardKind { Sentence, Vocabulary }
public enum Exercise { Reading, Listening, Speaking }
public enum Rating { Again = 1, Hard, Good, Easy }

public sealed class Card
{
    public string Id { get; set; } = "";
    public string LessonId { get; set; } = "";
    public string CourseId { get; set; } = "de-en";
    public long OwnerId { get; set; }
    public CardKind Kind { get; set; }
    public int Order { get; set; }
    public string German { get; set; } = "";
    public string Meaning { get; set; } = "";
    public string? Tip { get; set; }
    public string? Pattern { get; set; }
    public string? Examples { get; set; }
}
public sealed class Learner
{
    public long Id { get; set; }
    public string CourseId { get; set; } = "de-en";
    public bool Onboarded { get; set; }
    public string TimeZone { get; set; } = "Asia/Tehran";
    public int? ReminderMinute { get; set; } = 18 * 60;
    public string? LastReminderDate { get; set; }
    public Exercise? PreferredMode { get; set; }
    public string? ActiveCardId { get; set; }
    public string? PromptToken { get; set; }
    public Exercise ActiveMode { get; set; }
    public bool Revealed { get; set; }
}
public sealed class Progress
{
    public long LearnerId { get; set; }
    public string CardId { get; set; } = "";
    public double Stability { get; set; }
    public double Difficulty { get; set; }
    public DateTime DueUtc { get; set; }
    public DateTime LastReviewUtc { get; set; }
    public int Reviews { get; set; }
    public int Lapses { get; set; }
}
public sealed class ReviewLog
{
    public string Id { get; set; } = ""; // unique prompt token, prevents double rating
    public long LearnerId { get; set; }
    public string CardId { get; set; } = "";
    public DateTime ReviewedUtc { get; set; }
    public DateTime DueUtc { get; set; }
    public string LocalDate { get; set; } = "";
    public Rating Rating { get; set; }
    public Exercise Mode { get; set; }
    public bool FirstReview { get; set; }
    public double Stability { get; set; }
    public double Difficulty { get; set; }
}
public sealed class AudioEntry
{
    public string Key { get; set; } = "";
    public string FileId { get; set; } = "";
}
// Keep synthesized MP3s independently of Telegram's file-ID lifecycle.
public sealed class CachedSpeech
{
    public string Key { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
}
// A single persistent Telegram study message; independent of FSRS prompt state.
public sealed class PromptMessage
{
    public long LearnerId { get; set; }
    public int MessageId { get; set; }
    public bool HasAudio { get; set; }
    public bool Slow { get; set; }
}
// A failed card stays in the current learning queue until recalled confidently.
public sealed class RetryCard
{
    public long LearnerId { get; set; }
    public string CardId { get; set; } = "";
    public bool Practice { get; set; }
    public int Remaining { get; set; }
    public long QueueOrder { get; set; }
    public Exercise Mode { get; set; }
}
// A learner-wide playback preference, independent of the current Telegram message.
public sealed class AudioPreference
{
    public long LearnerId { get; set; }
    public bool Slow { get; set; }
}
public sealed class TrainerDb(DbContextOptions<TrainerDb> options) : DbContext(options)
{
    // A context is scoped to one update/learner. Never reuse it across learners.
    public string CourseScope { get; private set; } = "de-en";
    public long? LearnerScope { get; private set; }
    public void SetScope(string course, long? learner)
    {
        if (ChangeTracker.Entries().Any()) throw new InvalidOperationException("Set scope before reading entities.");
        if (course is not ("de-en" or "en-fa")) throw new InvalidOperationException("Unsupported course.");
        CourseScope = course; LearnerScope = learner;
    }
    public DbSet<Card> Cards => Set<Card>();
    public DbSet<Learner> Learners => Set<Learner>();
    public DbSet<Progress> Progress => Set<Progress>();
    public DbSet<ReviewLog> Reviews => Set<ReviewLog>();
    public DbSet<AudioEntry> Audio => Set<AudioEntry>();
    public DbSet<CachedSpeech> CachedSpeech => Set<CachedSpeech>();

    public Task EnsureSpeechCacheSchemaAsync(CancellationToken ct = default) =>
        Database.ExecuteSqlRawAsync(
            "CREATE TABLE IF NOT EXISTS CachedSpeech (Key TEXT NOT NULL PRIMARY KEY, Bytes BLOB NOT NULL);", ct);
    public DbSet<PromptMessage> PromptMessages => Set<PromptMessage>();
    public DbSet<RetryCard> RetryCards => Set<RetryCard>();
    public DbSet<AudioPreference> AudioPreferences => Set<AudioPreference>();

    public Task EnsureAudioPreferenceSchemaAsync(CancellationToken ct = default) =>
        Database.ExecuteSqlRawAsync(
            "CREATE TABLE IF NOT EXISTS AudioPreferences (LearnerId INTEGER NOT NULL PRIMARY KEY, Slow INTEGER NOT NULL, FOREIGN KEY (LearnerId) REFERENCES Learners (Id) ON DELETE CASCADE);", ct);

    // Existing installations were initialized with EnsureCreated; add the new table
    // without touching their saved lessons, progress, history or audio cache.
    public Task EnsureRetrySchemaAsync(CancellationToken ct = default) =>
        Database.ExecuteSqlRawAsync(
            "CREATE TABLE IF NOT EXISTS RetryCards (LearnerId INTEGER NOT NULL, CardId TEXT NOT NULL, Practice INTEGER NOT NULL DEFAULT 0, Remaining INTEGER NOT NULL, QueueOrder INTEGER NOT NULL, Mode INTEGER NOT NULL, PRIMARY KEY (LearnerId, CardId), FOREIGN KEY (LearnerId, CardId) REFERENCES Progress (LearnerId, CardId) ON DELETE CASCADE);", ct);
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Card>().HasQueryFilter(c => c.CourseId == CourseScope &&
            (c.OwnerId == 0 || (LearnerScope != null && c.OwnerId == LearnerScope)));
        b.Entity<Progress>().HasQueryFilter(p => (LearnerScope == null || p.LearnerId == LearnerScope) && Cards.Any(c => c.Id == p.CardId));
        b.Entity<ReviewLog>().HasQueryFilter(p => (LearnerScope == null || p.LearnerId == LearnerScope) && Cards.Any(c => c.Id == p.CardId));
        b.Entity<RetryCard>().HasQueryFilter(p => (LearnerScope == null || p.LearnerId == LearnerScope) && Cards.Any(c => c.Id == p.CardId));
        b.Entity<Learner>().Property(x => x.Id).ValueGeneratedNever();
        b.Entity<AudioPreference>().HasKey(x => x.LearnerId);
        b.Entity<AudioPreference>().Property(x => x.LearnerId).ValueGeneratedNever();
        b.Entity<AudioPreference>().HasOne<Learner>().WithOne().HasForeignKey<AudioPreference>(x => x.LearnerId);
        b.Entity<Progress>().HasKey(x => new { x.LearnerId, x.CardId });
        b.Entity<Progress>().Property(x => x.DueUtc).HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        b.Entity<Progress>().Property(x => x.LastReviewUtc).HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        b.Entity<ReviewLog>().Property(x => x.ReviewedUtc).HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        b.Entity<ReviewLog>().Property(x => x.DueUtc).HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        b.Entity<Progress>().HasIndex(x => new { x.LearnerId, x.DueUtc });
        b.Entity<ReviewLog>().HasIndex(x => new { x.LearnerId, x.LocalDate });
        b.Entity<AudioEntry>().HasKey(x => x.Key);
        b.Entity<CachedSpeech>().HasKey(x => x.Key);
        b.Entity<RetryCard>().HasKey(x => new { x.LearnerId, x.CardId });
        b.Entity<RetryCard>().HasOne<Progress>().WithMany().HasForeignKey(x => new { x.LearnerId, x.CardId });
        b.Entity<PromptMessage>().HasKey(x => x.LearnerId);
        b.Entity<PromptMessage>().Property(x => x.LearnerId).ValueGeneratedNever();
        b.Entity<Progress>().HasOne<Card>().WithMany().HasForeignKey(x => x.CardId);
        b.Entity<Progress>().HasOne<Learner>().WithMany().HasForeignKey(x => x.LearnerId);
        b.Entity<ReviewLog>().HasOne<Card>().WithMany().HasForeignKey(x => x.CardId);
        b.Entity<ReviewLog>().HasOne<Learner>().WithMany().HasForeignKey(x => x.LearnerId);
    }
}
