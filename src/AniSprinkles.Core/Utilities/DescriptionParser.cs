using System.Text;
using System.Text.RegularExpressions;

namespace AniSprinkles.Utilities;

/// <summary>
/// AniList character descriptions follow a convention: one or more lines of
/// <c>__Label:__ value</c> (or <c>**Label:** value</c>) markdown stat rows at the top, optionally wrapped in
/// <c>~!...!~</c> spoiler markers, followed by a blank line, then the prose biography.
/// This parser splits that structure so the UI can render stats as a key-value card
/// and prose as a separate Read-more card. Staff descriptions are usually pure prose;
/// the parser falls through to an empty Stats list and the full input as Prose.
/// </summary>
public static class DescriptionParser
{
    // Label has no colons (the colon ends the label) and none of its own marker character (which
    // would collide with the bold markers). Everything between a matching pair of bold markers,
    // which Markdown spells <c>__</c> or <c>**</c>.
    //
    // Both spellings of the separator are accepted, because AniList editors write both:
    // <c>__Height:__ 172 cm</c> and <c>__Height__: 145-180 cm</c>. Only the first used to parse,
    // and since a miss on the opening line latches the parser into prose for the rest of the
    // description, a bio starting with the second form lost its whole stat card — later rows in
    // the valid spelling included.
    private static readonly Regex StatLineRegex = new(
        @"^(?:__(?<label>[^_:]+)(?::__|__\s*:)|\*\*(?<label>[^*:]+)(?::\*\*|\*\*\s*:))\s*(?<value>.+?)\s*$",
        RegexOptions.Compiled);

    public static ParsedDescription Parse(string? description)
    {
        if (string.IsNullOrEmpty(description))
        {
            return ParsedDescription.Empty;
        }

        var stats = new List<DescriptionStatRow>();
        var proseBuilder = new StringBuilder();
        var foundProse = false;
        var openSpoilers = OpenSpoilers.None;
        var lineEnd = -1;

        foreach (var rawLine in description.Split('\n'))
        {
            lineEnd += rawLine.Length + 1;
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0)
            {
                if (foundProse)
                {
                    proseBuilder.AppendLine();
                }
                continue;
            }

            // A block of spoiler rows can close on a line of its own, which is neither a stat nor prose.
            if (!foundProse && openSpoilers.Depth > 0 && line == SpoilerMarkup.Close)
            {
                openSpoilers = openSpoilers with { Depth = openSpoilers.Depth - 1 };
                continue;
            }

            DescriptionStatRow? stat = null;
            if (!foundProse)
            {
                stat = TryParseStatLine(line, description[Math.Min(lineEnd, description.Length)..], ref openSpoilers);
            }

            if (stat is not null)
            {
                stats.Add(stat);
            }
            else
            {
                foundProse = true;
                proseBuilder.AppendLine(rawLine);
            }
        }

        var prose = proseBuilder.ToString().Trim();

        // A spoiler that opened on a stat row and runs on into the prose left its opening marker on
        // the row, so the prose needs it back to stay hidden. Every level goes back, so that one left
        // unclosed still hides up to the last close. If the prose closes none of them they stay off, or
        // they would pair with the close of its own spoilers and hide everything before it.
        if (SpoilerMarkup.CountClosed(prose, openSpoilers.Depth) > 0)
        {
            prose = openSpoilers.Reopen() + prose;
        }

        return new ParsedDescription
        {
            Stats = stats,
            Prose = prose,
        };
    }

    /// <param name="following">Everything after the line.</param>
    /// <param name="openSpoilers">
    /// Carries the spoilers opened on earlier lines that are still open. AniList wraps several
    /// consecutive stat rows in one block rather than marking each row, and handling only the
    /// single-line form meant the opening line failed to parse — which ended the stats section early
    /// and dropped every row after it, spoiler or not, into the prose card. Only updated when the line
    /// is a stat row, so it still describes where the prose begins when it isn't.
    /// </param>
    private static DescriptionStatRow? TryParseStatLine(string line, string following, ref OpenSpoilers openSpoilers)
    {
        var openAfter = SpoilerMarkup.OpenAfter(line, following, openSpoilers);
        var isRowSpoiler = openSpoilers.Depth > 0;

        if (!isRowSpoiler && line.StartsWith(SpoilerMarkup.Open, StringComparison.Ordinal))
        {
            isRowSpoiler = true;
            line = SpoilerMarkup.StripOpening(line);
        }

        var match = StatLineRegex.Match(line);
        if (!match.Success)
        {
            return null;
        }

        var label = match.Groups["label"].Value.Trim();
        var value = match.Groups["value"].Value.Trim();
        if (label.Length == 0)
        {
            return null;
        }

        if (!isRowSpoiler && openAfter.Depth > 0)
        {
            // A spoiler that opens in the value and closes further down can only be hidden in one
            // piece, so the row belongs with the lines it runs on into.
            if (SpoilerMarkup.CountClosed(following, openAfter.Depth) > 0)
            {
                return null;
            }

            // Nothing closes it, so it is only text ("Nyaa~!") and must not mask the rows after it.
            openAfter = OpenSpoilers.None;
        }

        // Detect inline spoiler wrapping the entire value (label visible, value hidden).
        var isValueSpoiler = !isRowSpoiler && IsOneSpoiler(value);
        if (isValueSpoiler)
        {
            value = RemoveMarkers(value, depth: 0, following);
        }
        else if (isRowSpoiler)
        {
            // The row is hidden as a whole, so markers left inside it have nothing more to say.
            value = RemoveMarkers(value, Math.Max(1, openSpoilers.Depth), following);
            if (value.Length == 0)
            {
                return null;
            }
        }

        openSpoilers = openAfter;

        return new DescriptionStatRow
        {
            Label = label,
            Value = value,
            IsRowSpoiler = isRowSpoiler,
            IsValueSpoiler = isValueSpoiler,
        };
    }

    // A seam only matters between two pieces of text.
    private static string RemoveMarkers(string value, int depth, string following)
        => SpoilerMarkup.RemoveMarkers(value, depth, following).Trim(' ', '\t', SpoilerMarkup.Seam);

    // One spoiler from end to end, as opposed to text that starts with one and ends with another.
    private static bool IsOneSpoiler(string text)
        => SpoilerMarkup.FindRegions(text) is [var region] && region.Start == 0 && region.End == text.Length;
}

public sealed class ParsedDescription
{
    public static ParsedDescription Empty { get; } = new();

    public IReadOnlyList<DescriptionStatRow> Stats { get; init; } = [];
    public string Prose { get; init; } = string.Empty;

    /// <summary>
    /// Adds AniList's own <c>height</c> field as the first stat row (#238).
    /// <para>
    /// AniList is moving heights out of descriptions and into the field one entry at a time, so both
    /// sources have to work. The field wins where an entry has both: the row it replaces is dropped,
    /// spoiler or not, so height never shows twice.
    /// </para>
    /// </summary>
    public ParsedDescription WithHeight(Height? height)
    {
        var row = HeightFormatter.ToStatRow(height);
        if (row is null)
        {
            return this;
        }

        return new ParsedDescription
        {
            Stats = [row, .. Stats.Where(s => !IsHeight(s.Label))],
            Prose = Prose,
        };
    }

    private static bool IsHeight(string label)
        => string.Equals(label, HeightFormatter.Label, StringComparison.OrdinalIgnoreCase)
        || string.Equals(label, HeightFormatter.InitialLabel, StringComparison.OrdinalIgnoreCase);
}

public sealed class DescriptionStatRow
{
    public required string Label { get; init; }

    /// <summary>
    /// Still Markdown, and can hold a <see cref="SpoilerMarkup.Seam"/>: show it through
    /// <see cref="SpoilerHtmlProcessor"/>, never directly.
    /// </summary>
    public required string Value { get; init; }

    public bool IsRowSpoiler { get; init; }

    /// <summary>The whole value is one spoiler. <see cref="Value"/> has had its markers removed.</summary>
    public bool IsValueSpoiler { get; init; }

    /// <summary>Anything here is a spoiler: the row, its value, or only a part of its value.</summary>
    public bool HasSpoiler => IsRowSpoiler || IsValueSpoiler || SpoilerHtmlProcessor.ContainsSpoilers(Value);
}
