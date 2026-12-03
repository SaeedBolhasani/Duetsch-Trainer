using DeutschTrainer.Core;
using Xunit;

namespace DeutschTrainer.Tests;
public sealed class FsrsTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
    [Theory]
    [InlineData(Rating.Again, .212, 1440)]
    [InlineData(Rating.Hard, 1.2931, 1440)]
    [InlineData(Rating.Good, 2.3065, 2880)]
    [InlineData(Rating.Easy, 8.2956, 11520)]
    public void InitialReviewUsesDefaultWeights(Rating rating, double stability, int minutes)
    {
        var p = new Progress(); Fsrs.Apply(p, rating, Now);
        Assert.Equal(stability, p.Stability, 6); Assert.Equal(Now.AddMinutes(minutes), p.DueUtc);
        Assert.InRange(p.Difficulty, 1, 10); Assert.Equal(1, p.Reviews);
    }
    [Theory]
    [InlineData(.2)] [InlineData(10)] [InlineData(100)]
    public void RetentionAtStabilityIs90Percent(double s) => Assert.Equal(.9, Fsrs.Retrievability(s, s), 10);
    [Fact]
    public void SuccessfulReviewImprovesStabilityAndLapseDecreasesIt()
    {
        var p = new Progress(); Fsrs.Apply(p, Rating.Good, Now); var initial = p.Stability;
        Fsrs.Apply(p, Rating.Good, Now.AddDays(3)); Assert.True(p.Stability > initial);
        var after = p.Stability; Fsrs.Apply(p, Rating.Again, Now.AddDays(15));
        Assert.True(p.Stability < after); Assert.Equal(1, p.Lapses);
    }
    [Fact]
    public void SameDayGoodDoesNotReduceStability()
    {
        var p = new Progress(); Fsrs.Apply(p, Rating.Again, Now); var s = p.Stability;
        Fsrs.Apply(p, Rating.Good, Now.AddMinutes(10)); Assert.True(p.Stability >= s);
    }
    [Fact]
    public void InvalidRatingRejected() => Assert.Throws<ArgumentOutOfRangeException>(() => Fsrs.Apply(new(), (Rating)0, Now));
    [Fact]
    public void ReminderUsesLocalTimeAndIsOncePerDate()
    {
        var u = new Learner { TimeZone = "Europe/Berlin", ReminderMinute = 13 * 60 };
        Assert.False(Study.ReminderDue(u, Now.AddMinutes(-1))); Assert.True(Study.ReminderDue(u, Now));
        u.LastReminderDate = "2026-11-28"; Assert.False(Study.ReminderDue(u, Now));
        u.ReminderMinute = null; Assert.False(Study.ReminderDue(u, Now.AddDays(1)));
    }
    [Fact]
    public void SsmlEscapesTextAndSetsRate()
    {
        var ssml = AzureSpeech.Ssml("A & B < C", true, "de-DE-KatjaNeural");
        Assert.Contains("-25%", ssml); Assert.Contains("A &amp; B &lt; C", ssml);
    }
}
