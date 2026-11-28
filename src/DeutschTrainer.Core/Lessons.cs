using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace DeutschTrainer.Core;

public sealed record Lesson(int SchemaVersion, string LessonId, string Title, List<LessonCard> Cards);
public sealed record LessonCard(string Id, CardKind Kind, string German, string Meaning,
    string? Tip = null, string? Pattern = null, string[]? Examples = null);
public static class Lessons
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    private static bool ValidId(string? s) => s is { Length: > 0 and <= 64 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool ValidText(string? s, int max) => !string.IsNullOrWhiteSpace(s) && s.Length <= max;
    public static async Task<int> ImportAsync(TrainerDb db, Stream stream, CancellationToken ct = default)
    {
        var lesson = await JsonSerializer.DeserializeAsync<Lesson>(stream, Json, ct) ?? throw new InvalidDataException("Empty lesson.");
        if (lesson.SchemaVersion != 1 || !ValidId(lesson.LessonId) || !ValidText(lesson.Title, 200) || lesson.Cards is not { Count: > 0 and <= 1000 })
            throw new InvalidDataException("Invalid lesson header or unsupported schema.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in lesson.Cards)
        {
            if (c is null || !ValidId(c.Id) || !seen.Add(c.Id) || !Enum.IsDefined(c.Kind) ||
                !ValidText(c.German, 500) || !ValidText(c.Meaning, 500) ||
                c.Tip?.Length > 400 || c.Pattern?.Length > 300 ||
                (c.Examples != null && (c.Examples.Length > 3 || c.Examples.Any(e => !ValidText(e, 300)))))
                throw new InvalidDataException("Invalid or duplicate card: " + c?.Id);
        }
        var ids = seen.ToArray();
        var existing = await db.Cards.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        foreach (var c in lesson.Cards)
            if (existing.TryGetValue(c.Id, out var old) && (old.LessonId != lesson.LessonId || old.German != c.German || old.Meaning != c.Meaning || old.Kind != c.Kind))
                throw new InvalidDataException($"Card {c.Id} changes its learning identity. Use a new ID.");
        for (int i = 0; i < lesson.Cards.Count; i++)
        {
            var c = lesson.Cards[i];
            if (!existing.TryGetValue(c.Id, out var row))
            {
                row = new Card { Id = c.Id, LessonId = lesson.LessonId, Kind = c.Kind, German = c.German, Meaning = c.Meaning };
                db.Cards.Add(row);
            }
            row.Order = i; row.Tip = c.Tip; row.Pattern = c.Pattern;
            row.Examples = c.Examples is null ? null : string.Join("\n", c.Examples);
        }
        await db.SaveChangesAsync(ct); // atomic EF transaction for all changes
        return lesson.Cards.Count;
    }
}
