using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace DeutschTrainer.Core;

public sealed record DailyActivity(string Day, int Reviews, int NewCards);
public sealed record RatingTotals(int Again, int Hard, int Good, int Easy)
{
    public int Total => Again + Hard + Good + Easy;
    public double? RecallPercent => Total == 0 ? null : 100d * (Total - Again) / Total;
}
public sealed record Coverage(int Introduced, int Total);
public sealed record DueDay(string Day, int Count);
public sealed record DashboardData(int Days, StudyStats Summary, Coverage Sentences, Coverage Vocabulary,
    IReadOnlyList<DailyActivity> Activity, RatingTotals Ratings, IReadOnlyList<DueDay> Upcoming,
    int TotalReviews, int Reading, int Listening, int Speaking);

public static class ProgressDashboard
{
    public static async Task<DashboardData> Load(TrainerDb db, Study study, Learner learner, int days, CancellationToken ct)
    {
        if (days is not (7 or 30)) throw new ArgumentOutOfRangeException(nameof(days));
        var now = study.Now;
        var today = DateOnly.FromDateTime(Study.LocalNow(learner, now));
        string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var first = today.AddDays(1 - days);
        var summary = await study.Stats(learner, ct);
        var logs = await db.Reviews.AsNoTracking().Where(x => x.LearnerId == learner.Id)
            .Select(x => new { x.LocalDate, x.FirstReview, x.Rating, x.Mode }).ToListAsync(ct);
        var period = logs.Where(x => string.CompareOrdinal(x.LocalDate, Day(first)) >= 0 &&
                                     string.CompareOrdinal(x.LocalDate, Day(today)) <= 0).ToArray();
        var activity = Enumerable.Range(0, days).Select(i =>
        {
            string date = Day(first.AddDays(i));
            var rows = period.Where(x => x.LocalDate == date).ToArray();
            return new DailyActivity(date, rows.Length, rows.Count(x => x.FirstReview));
        }).ToArray();
        var totals = new RatingTotals(period.Count(x => x.Rating == Rating.Again),
            period.Count(x => x.Rating == Rating.Hard), period.Count(x => x.Rating == Rating.Good),
            period.Count(x => x.Rating == Rating.Easy));
        var cards = await db.Cards.AsNoTracking().Select(c => new { c.Id, c.Kind }).ToListAsync(ct);
        var progress = await db.Progress.AsNoTracking().Where(p => p.LearnerId == learner.Id)
            .Select(p => new { p.CardId, p.DueUtc, p.LastReviewUtc }).ToListAsync(ct);
        var introduced = progress.Select(x => x.CardId).ToHashSet();
        Coverage Count(CardKind kind) => new(cards.Count(x => x.Kind == kind && introduced.Contains(x.Id)), cards.Count(x => x.Kind == kind));
        var retryIds = (await db.RetryCards.AsNoTracking().Where(r => r.LearnerId == learner.Id)
            .Select(r => r.CardId).ToListAsync(ct)).ToHashSet();
        // Pending retries and overdue cards are counted separately.
        var upcoming = Enumerable.Range(0, 7).Select(i =>
        {
            var date = today.AddDays(i);
            return new DueDay(Day(date), progress.Count(p => !retryIds.Contains(p.CardId) && date > today &&
                Study.DueDate(learner, p.DueUtc, p.LastReviewUtc) == date));
        }).ToArray();
        return new(days, summary, Count(CardKind.Sentence), Count(CardKind.Vocabulary), activity, totals,
            upcoming, logs.Count, period.Count(x => x.Mode == Exercise.Reading),
            period.Count(x => x.Mode == Exercise.Listening), period.Count(x => x.Mode == Exercise.Speaking));
    }
}
