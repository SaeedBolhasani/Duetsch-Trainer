using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using System.Xml.Linq;

namespace DeutschTrainer.Core;

public interface ISpeech
{
    string CacheIdentity { get; }
    Task<byte[]> Generate(string text, bool slow, CancellationToken ct);
}
public interface IAudioTransport
{
    Task<string?> TrySendCached(long chat, string fileId, bool slow, CancellationToken ct);
    Task<string> Upload(long chat, byte[] bytes, bool slow, CancellationToken ct);
}
public sealed class AudioService(TrainerDb db, ISpeech speech, IAudioTransport transport, string botIdentity, Action<string>? diagnostic = null)
{
    public Task Send(long chat, string text, bool slow, CancellationToken ct) =>
        Send(text, slow, (id, token) => transport.TrySendCached(chat, id, slow, token),
            (bytes, token) => transport.Upload(chat, bytes, slow, token), ct);

    // Allow the card presenter to edit or send a Telegram audio message with its caption
    // while retaining the same persistent cache and invalid-file fallback.
    public async Task Send(string text, bool slow,
        Func<string, CancellationToken, Task<string?>> cached,
        Func<byte[], CancellationToken, Task<string>> upload, CancellationToken ct)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{botIdentity}\n{speech.CacheIdentity}\n{slow}\n{text}")));
        var row = await db.Audio.FindAsync([key], ct);
        if (row != null && !string.IsNullOrWhiteSpace(row.FileId))
        {
            string? newId = await cached(row.FileId, ct);
            if (!string.IsNullOrWhiteSpace(newId))
            {
                diagnostic?.Invoke("Telegram file-ID cache hit");
                if (newId != row.FileId) { row.FileId = newId; await db.SaveChangesAsync(ct); }
                return;
            }
            diagnostic?.Invoke("Telegram rejected cached file ID; checking local MP3");
        }

        // Synthesis identity is independent of the bot token/ID. Existing Telegram
        // keys are intentionally unchanged so older file-ID entries remain usable.
        var speechKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{speech.CacheIdentity}\n{slow}\n{text}")));
        var local = await db.CachedSpeech.FindAsync([speechKey], ct);
        byte[] bytes;
        if (local != null && local.Bytes.Length > 0)
        {
            bytes = local.Bytes;
            diagnostic?.Invoke("Local MP3 cache hit");
        }
        else
        {
            diagnostic?.Invoke("Audio cache miss; synthesizing");
            bytes = await speech.Generate(text, slow, ct);
            if (bytes.Length == 0) throw new InvalidDataException("Speech provider returned empty audio.");
            if (local == null) db.CachedSpeech.Add(new CachedSpeech { Key = speechKey, Bytes = bytes });
            else local.Bytes = bytes;
            // Commit before Telegram delivery. A failed upload must not discard synthesis.
            await db.SaveChangesAsync(ct);
        }
        var fileId = await upload(bytes, ct);
        if (string.IsNullOrWhiteSpace(fileId)) throw new InvalidDataException("Telegram returned no audio file ID.");
        if (row == null) db.Audio.Add(new AudioEntry { Key = key, FileId = fileId });
        else row.FileId = fileId;
        await db.SaveChangesAsync(ct);
    }
}
public sealed class AzureSpeech(HttpClient http, string region, string key, string voice) : ISpeech
{
    public string CacheIdentity => $"azure:{Locale(voice)}:{voice}:mp3-24khz-96k:v1:0%/-25%";
    private static string Locale(string voice) => string.Join("-", voice.Split('-').Take(2));
    public static string Ssml(string text, bool slow, string voice)
    {
        XNamespace ns = "http://www.w3.org/2001/10/synthesis";
        return new XElement(ns + "speak", new XAttribute("version", "1.0"),
            new XAttribute(XNamespace.Xml + "lang", Locale(voice)),
            new XElement(ns + "voice", new XAttribute("name", voice),
                new XElement(ns + "prosody", new XAttribute("rate", slow ? "-25%" : "0%"), text)))
            .ToString(SaveOptions.DisableFormatting);
    }
    public async Task<byte[]> Generate(string text, bool slow, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Speech key not configured.");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{region}.tts.speech.microsoft.com/cognitiveservices/v1");
        req.Headers.Add("Ocp-Apim-Subscription-Key", key);
        req.Headers.Add("X-Microsoft-OutputFormat", "audio-24khz-96kbitrate-mono-mp3");
        req.Headers.UserAgent.ParseAdd("DeutschTrainer/1.0");
        req.Content = new StringContent(Ssml(text, slow, voice), Encoding.UTF8, "application/ssml+xml");
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var result = await resp.Content.ReadAsByteArrayAsync(ct);
        if (result.Length == 0) throw new InvalidDataException("Speech provider returned empty audio.");
        return result;
    }
}
