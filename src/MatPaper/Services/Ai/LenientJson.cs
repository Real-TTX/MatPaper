using System.Text.Json;

namespace MatPaper.Services.Ai;

/// <summary>
/// Reads the one JSON object a model was asked for, forgivingly: inside a ``` fence, after a sentence of introduction, with trailing commas or comments.
/// What the object means is checked by the caller, never trusted.
/// </summary>
public static class LenientJson
{
    /// <summary>Opening braces that are tried: an answer of nothing but braces must not keep the worker busy.</summary>
    private const int MaxTries = 100;

    private const int MaxLength = 64_000;

    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 32 };

    /// <summary>
    /// The first object in <paramref name="text"/> that has one of <paramref name="properties"/>, or null: a model that thinks aloud with a brace in it, or wraps
    /// the answer in another object, is still read.
    /// </summary>
    public static JsonElement? Find(string? text, IReadOnlyCollection<string> properties)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxLength)
        {
            return null;
        }

        var start = text.IndexOf('{');
        for (var tries = 0; start >= 0 && tries < MaxTries; tries++)
        {
            if (Parse(text, start) is { } found && properties.Any(p => found.TryGetProperty(p, out _)))
            {
                return found;
            }

            start = text.IndexOf('{', start + 1);
        }

        return null;
    }

    /// <summary>The property as a text (a number as it is written), or null when it is missing, null or anything else.</summary>
    public static string? Text(this JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static JsonElement? Parse(string text, int start)
    {
        var end = MatchingBrace(text, start);
        if (end < 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text.AsMemory(start, end - start + 1), Options);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The closing brace of the object that starts at <paramref name="start"/>, aware of strings and escapes; -1 when it does not close.</summary>
    private static int MatchingBrace(string text, int start)
    {
        var depth = 0;
        var inString = false;
        for (var i = start; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '\\' when inString:
                    i++;
                    break;
                case '"':
                    inString = !inString;
                    break;
                case '{' when !inString:
                    depth++;
                    break;
                case '}' when !inString:
                    if (--depth == 0)
                    {
                        return i;
                    }

                    break;
            }
        }

        return -1;
    }
}
