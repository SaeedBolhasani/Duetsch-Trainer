using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace DeutschTrainer.Core;

public sealed record StudyStats(int Cards, int Learned, int Due, int TodayReviews, int TodayNew, int Again, int Streak, int PendingRetries = 0);
public sealed class Study(TrainerDb db, TimeProvider clock)
{
    public DateTime Now => clock.GetUtcNow().UtcDateTime;
    public static DateTime LocalNow(Learner u, DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.FindSystemTimeZoneById(u.TimeZone));
    public static string LocalDate(Learner u, DateTime utc) => LocalNow(u, utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    // Due dates are local calendar dates. Keep actual UTC timestamps for history.
    public static DateOnly CalendarDate(Learner u, DateTime utc) => DateOnly.FromDateTime(LocalNow(u, utc));
    public static DateTime StartOfDayUtc(Learner u, DateOnly date)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(u.TimeZone);
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        if (zone.IsAmbiguousTime(local))
            return new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max()).UtcDateTime;
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
    // Old installations may still have minute-based due times. Never repeat a completed
    // card on its last review date, even if that legacy due time has already passed.
    public static DateOnly DueDate(Learner u, DateTime due, DateTime lastReview)
    {
        var date = CalendarDate(u, due);
        var earliest = CalendarDate(u, lastReview).AddDays(1);
        return date < earliest ? earliest : date;
    }

    public async Task<bool> SlowAudio(Learner u, CancellationToken ct) =>
        (await db.AudioPreferences.FindAsync([u.Id], ct))?.Slow ?? false;

    public async Task SetAudioSpeed(Learner u, bool slow, CancellationToken ct)
    {
        var row = await db.AudioPreferences.FindAsync([u.Id], ct);
        if (row == null)
            db.AudioPreferences.Add(new AudioPreference { LearnerId = u.Id, Slow = slow });
        else row.Slow = slow;
        await db.SaveChangesAsync(ct);
    }
    public async Task<Learner> GetLearner(long id, string zone, int reminder, CancellationToken ct)
    {
        if (db.LearnerScope != null && db.LearnerScope != id) throw new InvalidOperationException("Learner scope mismatch.");
        var u = await db.Learners.FindAsync([id], ct);
        if (u != null)
        {
            if (u.CourseId != db.CourseScope) throw new InvalidOperationException("Learning language is fixed for this ID.");
            return u;
        }
        u = new Learner { Id = id, CourseId = db.CourseScope, TimeZone = zone, ReminderMinute = reminder };
        db.Learners.Add(u); await db.SaveChangesAsync(ct); return u;
    }
    public async Task<Card?> Next(Learner u, int sentenceLimit, int wordLimit, CancellationToken ct)
    {
        if (u.CourseId != db.CourseScope || (db.LearnerScope != null && db.LearnerScope != u.Id))
            throw new InvalidOperationException("Learner scope mismatch.");
        if (u.ActiveCardId != null)
        {
            var active = await db.Cards.SingleOrDefaultAsync(c => c.Id == u.ActiveCardId, ct);
            if (active != null) return active;
            Clear(u); await db.SaveChangesAsync(ct);
        }
        var now = Now;
        var today = CalendarDate(u, now);
        var tomorrow = StartOfDayUtc(u, today.AddDays(1));
        var todayStart = StartOfDayUtc(u, today);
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
            var candidates = await db.Progress.Where(p => p.LearnerId == u.Id && p.DueUtc < tomorrow &&
                p.LastReviewUtc < todayStart &&
                !db.RetryCards.Any(r => r.LearnerId == u.Id && r.CardId == p.CardId)).ToListAsync(ct);
            due = candidates.OrderBy(p => DueDate(u, p.DueUtc, p.LastReviewUtc)).ThenBy(p => p.CardId, StringComparer.Ordinal).FirstOrDefault();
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
    public async Task<int> ReviewAgain(Learner u, CancellationToken ct)
    {
        if (u.CourseId != db.CourseScope || (db.LearnerScope != null && db.LearnerScope != u.Id))
            throw new InvalidOperationException("Learner scope mismatch.");
        string day = LocalDate(u, Now);
        var ids = await db.Reviews.Where(r => r.LearnerId == u.Id && r.LocalDate == day)
            .Select(r => r.CardId).Distinct().OrderBy(x => x).ToListAsync(ct);
        var pending = await db.RetryCards.Where(r => r.LearnerId == u.Id).ToListAsync(ct);
        long order = pending.Select(r => r.QueueOrder).DefaultIfEmpty(0).Max();
        foreach (var id in ids)
            if (id != u.ActiveCardId && !pending.Any(r => r.CardId == id))
                db.RetryCards.Add(new RetryCard { LearnerId = u.Id, CardId = id, Practice = true,
                    QueueOrder = ++order, Mode = u.PreferredMode ?? Exercise.Reading });
        await db.SaveChangesAsync(ct);
        return ids.Count;
    }

    public async Task<Progress?> Rate(Learner u, string token, Rating rating, CancellationToken ct)
    {
        if (u.PromptToken != token || u.ActiveCardId == null || !u.Revealed || await db.Reviews.AnyAsync(r => r.Id == token, ct)) return null;
        if (!Enum.IsDefined(rating)) throw new ArgumentOutOfRangeException(nameof(rating));
        if (u.CourseId != db.CourseScope || (db.LearnerScope != null && db.LearnerScope != u.Id) ||
            !await db.Cards.AnyAsync(c => c.Id == u.ActiveCardId, ct)) return null;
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
        // Optional same-day practice never changes FSRS or review statistics.
        if (retry is { Practice: true })
        {
            if (needsRetry)
            {
                retry.Remaining = rating == Rating.Again ? 2 : 5;
                retry.QueueOrder = pending.Select(r => r.QueueOrder).DefaultIfEmpty(0L).Max() + 1;
                retry.Mode = u.ActiveMode;
            }
            else db.RetryCards.Remove(retry);
            Clear(u); await db.SaveChangesAsync(ct); return p;
        }
        if (retry == null)
        {
            if (p == null)
            {
                p = new Progress { LearnerId = u.Id, CardId = cardId };
                db.Progress.Add(p);
            }
            bool first = p.Reviews == 0;
            var elapsedDays = first ? 0 : CalendarDate(u, now).DayNumber - CalendarDate(u, p.LastReviewUtc).DayNumber;
            Fsrs.Apply(p, rating, now, elapsedDays);
            int intervalDays = Math.Max(1, (int)Math.Round((p.DueUtc - now).TotalDays));
            p.DueUtc = StartOfDayUtc(u, CalendarDate(u, now).AddDays(intervalDays));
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
                // An Again retry caps the interval at the next calendar day.
                if (rating == Rating.Again)
                    p.DueUtc = StartOfDayUtc(u, CalendarDate(u, p.LastReviewUtc).AddDays(1));
            }
            else
            {
                // Immediate recall is not another independent FSRS rating.
                // Anchor the conservative interval to the final successful recall.
                int intervalDays = DueDate(u, p.DueUtc, p.LastReviewUtc).DayNumber - CalendarDate(u, p.LastReviewUtc).DayNumber;
                p.LastReviewUtc = now;
                p.DueUtc = StartOfDayUtc(u, CalendarDate(u, now).AddDays(intervalDays));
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
        var date = CalendarDate(u, now);
        var todayStart = StartOfDayUtc(u, date);
        var tomorrow = StartOfDayUtc(u, date.AddDays(1));
        return new(await db.Cards.CountAsync(ct), await progress.CountAsync(ct),
            await progress.CountAsync(p => p.DueUtc < tomorrow && p.LastReviewUtc < todayStart && !retries.Any(r => r.CardId == p.CardId), ct),
            await today.CountAsync(ct), await today.CountAsync(r => r.FirstReview, ct), await today.CountAsync(r => r.Rating == Rating.Again, ct),
            streak, await retries.CountAsync(ct));
    }
    public static bool ReminderDue(Learner u, DateTime utc)
    {
        var local = LocalNow(u, utc);
        return u.ReminderMinute is int minute && local.Hour * 60 + local.Minute >= minute && u.LastReminderDate != LocalDate(u, utc);
    }
}
