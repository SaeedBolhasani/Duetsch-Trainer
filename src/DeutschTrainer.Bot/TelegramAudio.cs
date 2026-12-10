using DeutschTrainer.Core;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace DeutschTrainer.Bot;

public sealed class TelegramAudio(TelegramBotClient bot, string language = "German") : IAudioTransport
{
    public async Task<string?> TrySendCached(long chat, string fileId, bool slow, CancellationToken ct)
    {
        try { return (await bot.SendAudio(chat, fileId, title: Title(slow), cancellationToken: ct)).Audio!.FileId; }
        catch (ApiRequestException e) when (e.ErrorCode == 400 &&
            (e.Message.Contains("file identifier", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("file_id", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("file reference", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("FILE_REFERENCE", StringComparison.OrdinalIgnoreCase) || e.Message.Contains("wrong remote file", StringComparison.OrdinalIgnoreCase))) { return null; }
    }
    public async Task<string> Upload(long chat, byte[] bytes, bool slow, CancellationToken ct)
    {
        using var stream = new MemoryStream(bytes);
        return (await bot.SendAudio(chat, InputFile.FromStream(stream, "reference.mp3"), performer: "Deutsch Trainer", title: Title(slow), cancellationToken: ct)).Audio!.FileId;
    }
    private string Title(bool slow) => $"{language} · {(slow ? "slow" : "normal")}";
}
