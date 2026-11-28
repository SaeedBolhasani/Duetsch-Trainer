using System.Diagnostics;

namespace DeutschTrainer.Core;

// edge-tts uses Edge's online Read Aloud service without an account or API key.
public sealed class EdgeSpeech(string voice, string executable = "edge-tts") : ISpeech
{
    public string CacheIdentity => $"edge:{voice}:mp3-24khz-48k:v1:0%/-25%";

    public async Task<byte[]> Generate(string text, bool slow, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment["PYTHONUTF8"] = "1";
        start.ArgumentList.Add("--voice=" + voice);
        start.ArgumentList.Add("--rate=" + (slow ? "-25%" : "+0%"));
        start.ArgumentList.Add("--text=" + text);
        start.ArgumentList.Add("--write-media=-");
        using var process = new Process { StartInfo = start };
        process.Start();
        try
        {
            // Drain stderr concurrently so provider failures cannot block the process.
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            using var audio = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(audio, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            if (process.ExitCode != 0)
                throw new InvalidOperationException("Edge speech generation failed. Check outbound access or update edge-tts.");
            if (audio.Length == 0) throw new InvalidDataException("Edge returned empty audio.");
            return audio.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Edge speech generation timed out.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
