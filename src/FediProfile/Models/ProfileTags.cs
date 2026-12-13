using System.Text;
using System.Text.Json;
using System.Globalization;
using HtmlAgilityPack;

namespace FediProfile.Models;

/// <summary>Validates and normalizes public profile hashtags.</summary>
public static class ProfileTags
{
    /// <summary>Parses up to ten unique tags of at most thirty Unicode characters each.</summary>
    /// <param name="input">Whitespace or comma-separated tags with optional hash prefixes.</param>
    /// <returns>Lowercase, normalized tags without hash prefixes.</returns>
    /// <exception cref="ArgumentException">A tag contains invalid characters or exceeds a limit.</exception>
    public static IReadOnlyList<string> Parse(string input)
    {
        var tags = new List<string>();
        foreach (var token in input.Normalize(NormalizationForm.FormC).Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries).SelectMany(part => part.Split(',', StringSplitOptions.RemoveEmptyEntries)))
        {
            var tag = token.StartsWith('#') ? token[1..] : token;
            var characters = tag.EnumerateRunes().ToArray();
            if (characters.Length is 0 or > 30 ||
                characters.Any(character => !Rune.IsLetterOrDigit(character) && character.Value != '_'))
                throw new ArgumentException("Tags must contain 1-30 letters, numbers, or underscores, with an optional # prefix.");

            tag = tag.ToLowerInvariant();
            if (!tags.Contains(tag, StringComparer.Ordinal))
                tags.Add(tag);
            if (tags.Count > 10)
                throw new ArgumentException("Add no more than 10 unique tags.");
        }
        return tags;
    }

    /// <summary>Extracts supported hashtags from an ActivityPub actor's tags and bio.</summary>
    /// <param name="actor">The ActivityPub actor object.</param>
    /// <returns>Up to ten normalized profile tags.</returns>
    public static IReadOnlyList<string> FromActivityPub(JsonElement actor)
    {
        var candidates = new List<string>();
        if (actor.ValueKind != JsonValueKind.Object)
            return candidates;

        if (actor.TryGetProperty("tag", out var tags))
        {
            var items = tags.ValueKind == JsonValueKind.Array
                ? tags.EnumerateArray().ToArray()
                : tags.ValueKind == JsonValueKind.Object ? [tags] : [];
            foreach (var item in items)
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                    string.Equals(type.GetString(), "Hashtag", StringComparison.OrdinalIgnoreCase) &&
                    item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
                    name.GetString() is string tagName && tagName.StartsWith('#'))
                    candidates.Add(tagName);
            }
        }

        if (actor.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String)
        {
            var document = new HtmlDocument();
            document.LoadHtml(summary.GetString() ?? "");
            var text = new StringBuilder();
            AppendVisibleText(document.DocumentNode, text);
            candidates.AddRange(FindHashtags(HtmlEntity.DeEntitize(text.ToString())));
        }

        var result = new List<string>();
        foreach (var candidate in candidates)
        {
            try
            {
                var parsed = Parse(candidate);
                if (parsed.Count == 1 && !result.Contains(parsed[0], StringComparer.Ordinal))
                    result.Add(parsed[0]);
            }
            catch (ArgumentException)
            {
                Console.WriteLine("[Warning] Skipping an unsupported hashtag in the imported ActivityPub profile.");
            }

            if (result.Count == 10)
                break;
        }
        return result;
    }

    private static IEnumerable<string> FindHashtags(string text)
    {
        var characters = text.Normalize(NormalizationForm.FormC).EnumerateRunes().ToArray();
        for (var index = 0; index < characters.Length; index++)
        {
            if (characters[index].Value != '#' ||
                (index > 0 && (IsTagCharacter(characters[index - 1]) || characters[index - 1].Value == '#')))
                continue;

            var tag = new StringBuilder("#");
            while (index + 1 < characters.Length && IsTagCharacter(characters[index + 1]))
                tag.Append(characters[++index].ToString());
            if (tag.Length > 1)
                yield return tag.ToString();
        }
    }

    private static bool IsTagCharacter(Rune character) =>
        Rune.IsLetterOrDigit(character) || character.Value == '_' ||
        Rune.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static void AppendVisibleText(HtmlNode node, StringBuilder text)
    {
        if (node.Name is "script" or "style")
            return;
        if (node.NodeType == HtmlNodeType.Text)
            text.Append(node.InnerText);
        else
        {
            var block = node.Name is "p" or "div" or "br" or "li";
            if (block) text.Append(' ');
            foreach (var child in node.ChildNodes)
                AppendVisibleText(child, text);
            if (block) text.Append(' ');
        }
    }
}
