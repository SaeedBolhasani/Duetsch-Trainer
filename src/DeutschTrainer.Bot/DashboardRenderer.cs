using System.Diagnostics;
using System.Text.Json;
using DeutschTrainer.Core;

namespace DeutschTrainer.Bot;

public static class DashboardRenderer
{
    public static async Task<byte[]> Render(DashboardData data, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var info = new ProcessStartInfo("/usr/bin/python3")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "render_progress.py"));
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Chart renderer unavailable.");
        using var output = new MemoryStream();
        try
        {
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output, token);
            var error = process.StandardError.ReadToEndAsync(token);
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(data, Lessons.Json).AsMemory(), token);
            process.StandardInput.Close();
            await Task.WhenAll(copy, process.WaitForExitAsync(token));
            var diagnostic = await error;
            if (process.ExitCode != 0 || output.Length == 0)
                throw new InvalidOperationException("Chart renderer failed: " + diagnostic);
            return output.ToArray();
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    public static string Summary(DashboardData d)
    {
        var s = d.Summary;
        string recall = d.Ratings.RecallPercent is double percent ? $"{percent:F0}%" : "—";
        return $"📊 Progress · {d.Days} days\n\n" +
            $"🔥 Streak: {s.Streak} days\n" +
            $"Today: {s.TodayReviews} reviews · {s.TodayNew} new · {s.Again} Again\n" +
            $"Introduced: {s.Learned}/{s.Cards} · Due now: {s.Due} · To retry: {s.PendingRetries}\n" +
            $"Sentences: {d.Sentences.Introduced}/{d.Sentences.Total} · Vocabulary: {d.Vocabulary.Introduced}/{d.Vocabulary.Total}\n" +
            $"Period: {d.Ratings.Total} reviews · Self-rated recall: {recall}\n" +
            $"Again {d.Ratings.Again} · Hard {d.Ratings.Hard} · Good {d.Ratings.Good} · Easy {d.Ratings.Easy}\n" +
            $"Reading {d.Reading} · Listening {d.Listening} · Speaking {d.Speaking}\n\n" +
            "Recall = ratings Hard, Good or Easy; not measured fluency.";
    }
}
