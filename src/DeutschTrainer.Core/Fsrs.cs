namespace DeutschTrainer.Core;

// FSRS-6 memory model; app-level learning/relearning steps are deliberately simple.
// Reference: https://github.com/open-spaced-repetition/fsrs4anki/wiki/The-Algorithm
public static class Fsrs
{
    private static readonly double[] W = [0.212, 1.2931, 2.3065, 8.2956, 6.4133, 0.8334,
        3.0194, 0.001, 1.8722, 0.1666, 0.796, 1.4835, 0.0614, 0.2629, 1.6483,
        0.6014, 1.8729, 0.5425, 0.0912, 0.0658, 0.1542];
    public const double DesiredRetention = .9;
    private static double Factor => Math.Pow(.9, -1 / W[20]) - 1;
    public static double Retrievability(double days, double stability) =>
        Math.Pow(1 + Factor * Math.Max(0, days) / Math.Max(.001, stability), -W[20]);
    private static double InitialDifficulty(int g) => W[4] - Math.Exp(W[5] * (g - 1)) + 1;
    public static void Apply(Progress p, Rating rating, DateTime nowUtc, int? elapsedCalendarDays = null)
    {
        int g = (int)rating;
        if (g is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(rating));
        double s, d;
        bool first = p.Reviews == 0;
        if (first) { s = W[g - 1]; d = InitialDifficulty(g); }
        else
        {
            double oldS = p.Stability, oldD = p.Difficulty;
            double days = Math.Max(0, elapsedCalendarDays ?? (nowUtc - p.LastReviewUtc).TotalDays);
            double r = Retrievability(Math.Floor(days), oldS);
            if (days < 1)
            {
                double increase = Math.Exp(W[17] * (g - 3 + W[18])) * Math.Pow(oldS, -W[19]);
                s = oldS * (g >= 3 ? Math.Max(1, increase) : increase);
            }
            else if (rating == Rating.Again)
            {
                s = Math.Min(oldS, W[11] * Math.Pow(oldD, -W[12]) *
                    (Math.Pow(oldS + 1, W[13]) - 1) * Math.Exp(W[14] * (1 - r)));
            }
            else
            {
                double hard = rating == Rating.Hard ? W[15] : 1;
                double easy = rating == Rating.Easy ? W[16] : 1;
                s = oldS * (1 + Math.Exp(W[8]) * (11 - oldD) * Math.Pow(oldS, -W[9]) *
                    (Math.Exp(W[10] * (1 - r)) - 1) * hard * easy);
            }
            d = W[7] * InitialDifficulty(4) + (1 - W[7]) *
                (oldD - W[6] * (g - 3) * (10 - oldD) / 9);
        }
        p.Stability = Math.Clamp(s, .001, 36500);
        p.Difficulty = Math.Clamp(d, 1, 10);
        if (!first && rating == Rating.Again) p.Lapses++;
        p.Reviews++;
        p.LastReviewUtc = nowUtc;
        double interval = p.Stability / Factor * (Math.Pow(DesiredRetention, -1 / W[20]) - 1);
        // Immediate relearning is handled by Study's retry queue, not the clock.
        p.DueUtc = nowUtc.AddDays(rating == Rating.Again ? 1 :
            Math.Clamp(Math.Round(interval, MidpointRounding.AwayFromZero), 1, 36500));
    }
}
