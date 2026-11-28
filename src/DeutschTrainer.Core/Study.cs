using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace DeutschTrainer.Core;

public sealed record StudyStats(int Cards, int Learned, int Due, int TodayReviews, int TodayNew, int Again, int Streak, int PendingRetries = 0);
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
        var pending = await db.RetryCards.Where(r => r.LearnerId == u.Id)
            .OrderBy(r => r.Remaining).ThenBy(r => r.QueueOrder).ThenBy(r => r.CardId).ToListAsync(ct);
        var retry = pending.FirstOrDefault(r => r.Remaining <= 0);
        Progress? due = null;
        Card? card = null;
        if (retry != null)
            card = await db.Cards.FindAsync([retry.CardId], ct);
        else
        {
            // A pending retry belongs to the session queue, even if its FSRS date is due.
            due = await db.Progress.Where(p => p.LearnerId == u.Id && p.DueUtc <= now &&
                !db.RetryCards.Any(r => r.LearnerId == u.Id && r.CardId == p.CardId))
                .OrderBy(p => p.DueUtc).ThenBy(p => p.CardId).FirstOrDefaultAsync(ct);
            if (due != null) card = await db.Cards.FindAsync([due.CardId], ct);
        }
        if (card == null && retry == null)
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
        // If the regular queue is exhausted, retry immediately rather than stopping.
        if (card == null && pending.Count > 0)
        {
            retry = pending[0];
            card = await db.Cards.FindAsync([retry.CardId], ct);
        }
        if (card == null) return null;
        // Retry the failed exercise itself; normal FSRS reviews still rotate modes.
        u.ActiveMode = u.PreferredMode ?? (retry?.Mode ?? (Exercise)((due?.Reviews ?? 0) % 3));
        u.ActiveCardId = card.Id; u.PromptToken = Guid.NewGuid().ToString("N"); u.Revealed = false;
        await db.SaveChangesAsync(ct); return card;
    }
    public async Task<Progress?> Rate(Learner u, string token, Rating rating, CancellationToken ct)
    {
        if (u.PromptToken != token || u.ActiveCardId == null || !u.Revealed || await db.Reviews.AnyAsync(r => r.Id == token, ct)) return null;
        if (!Enum.IsDefined(rating)) throw new ArgumentOutOfRangeException(nameof(rating));
        var cardId = u.ActiveCardId;
        var p = await db.Progress.FindAsync([u.Id, cardId], ct);
        var pending = await db.RetryCards.Where(r => r.LearnerId == u.Id).ToListAsync(ct);
        var retry = pending.FirstOrDefault(r => r.CardId == cardId);
        var now = Now;

        // Each other rated card moves pending cards closer to the front.
        // Repeated submissions of the same token are rejected by the active-prompt guard.
        foreach (var other in pending)
            if (other.CardId != cardId && other.Remaining > 0) other.Remaining--;

        bool needsRetry = rating is Rating.Again or Rating.Hard;
        if (retry == null)
        {
            if (p == null)
            {
                p = new Progress { LearnerId = u.Id, CardId = cardId };
                db.Progress.Add(p);
            }
            bool first = p.Reviews == 0;
            Fsrs.Apply(p, rating, now);
            db.Reviews.Add(new ReviewLog { Id = token, LearnerId = u.Id, CardId = p.CardId, ReviewedUtc = now,
                LocalDate = LocalDate(u, now), DueUtc = p.DueUtc, Rating = rating, Mode = u.ActiveMode,
                FirstReview = first, Stability = p.Stability, Difficulty = p.Difficulty });
            if (needsRetry)
            {
                retry = new RetryCard { LearnerId = u.Id, CardId = cardId };
                db.RetryCards.Add(retry);
            }
        }
        else if (p == null)
            throw new InvalidOperationException("Retry card has no FSRS progress.");

        if (retry != null)
        {
            if (needsRetry)
            {
                retry.Remaining = rating == Rating.Again ? 2 : 5;
                retry.QueueOrder = pending.Select(r => r.QueueOrder).DefaultIfEmpty(0L).Max() + 1;
                retry.Mode = u.ActiveMode;
                // A failed retry should never leave a longer Hard interval in place.
                if (rating == Rating.Again && p.DueUtc - p.LastReviewUtc > TimeSpan.FromMinutes(10))
                    p.DueUtc = p.LastReviewUtc.AddMinutes(10);
            }
            else
            {
                // Immediate recall is not another independent FSRS rating.
                // Anchor the conservative interval to the final successful recall.
                var interval = p.DueUtc - p.LastReviewUtc;
                p.LastReviewUtc = now;
                p.DueUtc = now + (interval > TimeSpan.Zero ? interval : TimeSpan.FromMinutes(10));
                db.RetryCards.Remove(retry);
            }
        }
        // Save queue, progress and cleared token atomically in the same database.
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
        var retries = db.RetryCards.Where(r => r.LearnerId == u.Id);
        return new(await db.Cards.CountAsync(ct), await progress.CountAsync(ct),
            await progress.CountAsync(p => p.DueUtc <= now && !retries.Any(r => r.CardId == p.CardId), ct),
            await today.CountAsync(ct), await today.CountAsync(r => r.FirstReview, ct), await today.CountAsync(r => r.Rating == Rating.Again, ct),
            streak, await retries.CountAsync(ct));
    }
    public static bool ReminderDue(Learner u, DateTime utc)
    {
        var local = LocalNow(u, utc);
        return u.ReminderMinute is int minute && local.Hour * 60 + local.Minute >= minute && u.LastReminderDate != LocalDate(u, utc);
    }
}
