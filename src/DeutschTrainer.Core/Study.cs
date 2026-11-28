using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace DeutschTrainer.Core;

public sealed record StudyStats(int Cards, int Learned, int Due, int TodayReviews, int TodayNew, int Again, int Streak);
public sealed class Study(TrainerDb db, TimeProvider clock)
{
    public DateTime Now => clock.GetUtcNow().UtcDateTime;
    public static DateTime LocalNow(Learner u, DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.FindSystemTimeZoneById(u.TimeZone));
    public static string LocalDate(Learner u, DateTime utc) => LocalNow(u, utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public async Task<Learner> GetLearner(long id, string zone, int reminder, CancellationToken ct)
    {
        var u = await db.Learners.FindAsync([id], ct);
        if (u != null) return u;
        u = new Learner { Id = id, TimeZone = zone, ReminderMinute = reminder };
        db.Learners.Add(u); await db.SaveChangesAsync(ct); return u;
    }
    public async Task<Card?> Next(Learner u, int sentenceLimit, int wordLimit, CancellationToken ct)
    {
        if (u.ActiveCardId != null) return await db.Cards.FindAsync([u.ActiveCardId], ct);
        var now = Now;
        var due = await db.Progress.Where(p => p.LearnerId == u.Id && p.DueUtc <= now)
            .OrderBy(p => p.DueUtc).ThenBy(p => p.CardId).FirstOrDefaultAsync(ct);
        Card? card;
        if (due != null) card = await db.Cards.FindAsync([due.CardId], ct);
        else
        {
            string day = LocalDate(u, now);
            var firsts = from r in db.Reviews join c in db.Cards on r.CardId equals c.Id
                         where r.LearnerId == u.Id && r.LocalDate == day && r.FirstReview select c.Kind;
            int sentences = await firsts.CountAsync(x => x == CardKind.Sentence, ct);
            int words = await firsts.CountAsync(x => x == CardKind.Vocabulary, ct);
            card = await db.Cards.Where(c => !db.Progress.Any(p => p.CardId == c.Id && p.LearnerId == u.Id) &&
                ((c.Kind == CardKind.Sentence && sentences < sentenceLimit) || (c.Kind == CardKind.Vocabulary && words < wordLimit)))
                .OrderBy(c => c.Kind).ThenBy(c => c.LessonId).ThenBy(c => c.Order).ThenBy(c => c.Id).FirstOrDefaultAsync(ct);
        }
        if (card == null) return null;
        // New material starts in reading; later reviews rotate unless user explicitly sets mode.
        u.ActiveMode = u.PreferredMode ?? (Exercise)((due?.Reviews ?? 0) % 3);
        u.ActiveCardId = card.Id; u.PromptToken = Guid.NewGuid().ToString("N"); u.Revealed = false;
        await db.SaveChangesAsync(ct); return card;
    }
    public async Task<Progress?> Rate(Learner u, string token, Rating rating, CancellationToken ct)
    {
        if (u.PromptToken != token || u.ActiveCardId == null || !u.Revealed || await db.Reviews.AnyAsync(r => r.Id == token, ct)) return null;
        var p = await db.Progress.FindAsync([u.Id, u.ActiveCardId], ct);
        if (p == null) { p = new Progress { LearnerId = u.Id, CardId = u.ActiveCardId }; db.Progress.Add(p); }
        bool first = p.Reviews == 0; var now = Now;
        Fsrs.Apply(p, rating, now);
        db.Reviews.Add(new ReviewLog { Id = token, LearnerId = u.Id, CardId = p.CardId, ReviewedUtc = now,
            LocalDate = LocalDate(u, now), DueUtc = p.DueUtc, Rating = rating, Mode = u.ActiveMode,
            FirstReview = first, Stability = p.Stability, Difficulty = p.Difficulty });
        Clear(u); await db.SaveChangesAsync(ct); return p;
    }
    public static void Clear(Learner u) { u.ActiveCardId = null; u.PromptToken = null; u.Revealed = false; }
    public async Task<StudyStats> Stats(Learner u, CancellationToken ct)
    {
        var day = LocalDate(u, Now); var now = Now;
        var logs = db.Reviews.Where(r => r.LearnerId == u.Id);
        var today = logs.Where(r => r.LocalDate == day);
        var days = (await logs.Select(r => r.LocalDate).Distinct().ToListAsync(ct)).ToHashSet();
        var cursor = DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!days.Contains(day)) cursor = cursor.AddDays(-1);
        int streak = 0; while (days.Contains(cursor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))) { streak++; cursor = cursor.AddDays(-1); }
        var progress = db.Progress.Where(p => p.LearnerId == u.Id);
        return new(await db.Cards.CountAsync(ct), await progress.CountAsync(ct), await progress.CountAsync(p => p.DueUtc <= now, ct),
            await today.CountAsync(ct), await today.CountAsync(r => r.FirstReview, ct), await today.CountAsync(r => r.Rating == Rating.Again, ct), streak);
    }
    public static bool ReminderDue(Learner u, DateTime utc)
    {
        var local = LocalNow(u, utc);
        return u.ReminderMinute is int minute && local.Hour * 60 + local.Minute >= minute && u.LastReminderDate != LocalDate(u, utc);
    }
}
