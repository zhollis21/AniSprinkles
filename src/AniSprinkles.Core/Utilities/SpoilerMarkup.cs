using System.Text;
using System.Text.RegularExpressions;

namespace AniSprinkles.Utilities;

/// <summary>One outermost spoiler. <see cref="Start"/> and <see cref="End"/> take in its markers.</summary>
/// <param name="Label">The author's label, or empty when there is none.</param>
internal readonly record struct SpoilerRegion(int Start, int End, string Label);

/// <summary>The spoilers still open at some point in a text.</summary>
/// <param name="Depth">How many there are.</param>
/// <param name="Label">The outermost one's label, or empty when there is none.</param>
internal readonly record struct OpenSpoilers(int Depth, string Label)
{
    public static OpenSpoilers None { get; } = new(0, string.Empty);

    /// <summary>
    /// The markers that open them again. Each carries a label, even an empty one, because bare markers
    /// in a row (<c>~!~!</c>) contain a closing one.
    /// </summary>
    public string Reopen()
        => Depth == 0 ? string.Empty : $"~!{{{Label}}}" + string.Concat(Enumerable.Repeat("~!{}", Depth - 1));
}

/// <summary>
/// Reads AniList's spoiler markup: <c>~!text!~</c>, <c>~!{Label} text!~</c>, and spoilers inside
/// spoilers. The one place that decides which markers belong together.
/// </summary>
internal static class SpoilerMarkup
{
    public const string Open = "~!";
    public const string Close = "!~";

    /// <summary>
    /// Left where a marker was removed, so the text either side of it cannot join up into Markdown the
    /// author never wrote. A private-use character that nothing in the Markdown pass matches;
    /// <see cref="SpoilerHtmlProcessor"/> takes it out afterwards.
    /// </summary>
    public const char Seam = '\uE002';

    // AniList's own rule: a label follows the marker directly and holds no curly braces, angle
    // brackets or line breaks. Anything else in braces is part of the spoiler, and so is a "label"
    // the spoiler closes inside.
    private static readonly Regex LeadingLabel = new(
        @"\G\{(?<label>(?:(?!!~)[^{}<>\r\n])*)\}",
        RegexOptions.Compiled);

    /// <summary>
    /// The outermost spoilers, in order. A spoiler runs to the marker that closes it, past any inside
    /// it. If it is never closed it runs to the last closing marker there is, because which marker the
    /// author forgot is unknowable and showing a spoiler is the worse mistake. A marker with no
    /// partner at all is ordinary text.
    /// </summary>
    public static List<SpoilerRegion> FindRegions(string text)
    {
        var regions = new List<SpoilerRegion>();
        var opening = default(Marker);
        var lastClose = -1;
        var depth = 0;

        foreach (var marker in Scan(text, depth))
        {
            if (marker.IsOpen && depth == 0)
            {
                opening = marker;
                lastClose = -1;
            }
            else if (!marker.IsOpen && depth > 0)
            {
                lastClose = marker.End;
                if (marker.DepthAfter == 0)
                {
                    regions.Add(new SpoilerRegion(opening.Start, lastClose, opening.Label));
                }
            }

            depth = marker.DepthAfter;
        }

        if (depth > 0 && lastClose >= 0)
        {
            regions.Add(new SpoilerRegion(opening.Start, lastClose, opening.Label));
        }

        return regions;
    }

    /// <summary>The spoilers still open after <paramref name="line"/>.</summary>
    /// <param name="following">The text after it, which can settle what a marker on the line means.</param>
    /// <param name="open">Those already open before it.</param>
    public static OpenSpoilers OpenAfter(string line, string following, OpenSpoilers open)
    {
        foreach (var marker in Scan(line + following, open.Depth).TakeWhile(marker => marker.Start < line.Length))
        {
            var isOutermost = marker.IsOpen && open.Depth == 0;
            open = new OpenSpoilers(marker.DepthAfter, isOutermost ? marker.Label : open.Label);
        }

        return open;
    }

    /// <summary>
    /// How many of the <paramref name="depth"/> spoilers already open before <paramref name="text"/>
    /// are closed somewhere in it. Spoilers it both opens and closes itself don't count.
    /// </summary>
    public static int CountClosed(string text, int depth)
        => depth - Scan(text, depth).Select(marker => marker.DepthAfter).Append(depth).Min();

    /// <summary>
    /// Takes the opening marker, and its label if it has one, off the front of
    /// <paramref name="text"/>, which has to start with that marker.
    /// </summary>
    public static string StripOpening(string text)
        => text[(Open.Length + LeadingLabel.Match(text, Open.Length).Length)..].TrimStart();

    /// <summary>Puts a <see cref="Seam"/> in place of every marker, along with the label an opening one carries.</summary>
    /// <param name="depth">How many spoilers were already open before <paramref name="text"/>.</param>
    /// <param name="following">The text after it, which can settle what a marker in it means.</param>
    public static string RemoveMarkers(string text, int depth = 0, string following = "")
    {
        var result = new StringBuilder();
        var position = 0;
        foreach (var marker in Scan(text + following, depth).TakeWhile(marker => marker.Start < text.Length))
        {
            result.Append(text, position, marker.Start - position).Append(Seam);
            position = marker.End;
        }

        return result.Append(text, position, text.Length - position).ToString();
    }

    /// <summary>Every marker in order. An opening one takes in its label.</summary>
    private static IEnumerable<Marker> Scan(string text, int depth)
    {
        var position = 0;
        var markerEnd = 0;
        while (position < text.Length - 1)
        {
            if (StartsWith(text, position, Open) && !(depth > 0 && IsTildeThenClose(text, position, markerEnd)))
            {
                var label = LeadingLabel.Match(text, position + Open.Length);
                var end = position + Open.Length + label.Length;
                depth++;
                yield return new Marker(position, end, IsOpen: true, label.Groups["label"].Value.Trim(), depth);
                position = markerEnd = end;
            }
            else if (StartsWith(text, position, Close))
            {
                var end = position + Close.Length;
                depth = Math.Max(0, depth - 1);
                yield return new Marker(position, end, IsOpen: false, string.Empty, depth);
                position = markerEnd = end;
            }
            else
            {
                position++;
            }
        }
    }

    // Inside a spoiler "~!~" could be either marker, and so could each one in a run such as "~!~!~".
    // What ends the run settles it. A tilde means text ending in a tilde ("bye~") and then closes,
    // because reading them as openings would leave the spoiler unclosed and on show. Anything else
    // means openings, and so does "~~", which is strikethrough at the start of a spoiler inside this
    // one, as long as a close is still to come.
    // A single tilde can start a spoiler too ("one ~!~two!~"). That is what it does when it leads
    // straight into text and nothing it could be the end of comes before it: only a space, another
    // marker (which ends at markerEnd) or the start of the text. "one~!~two" stays a close.
    private static bool IsTildeThenClose(string text, int position, int markerEnd)
    {
        if (!StartsWith(text, position + 1, Close))
        {
            return false;
        }

        var runEnd = position;
        while (StartsWith(text, runEnd, Open))
        {
            runEnd += Open.Length;
        }

        var endsInTilde = StartsWith(text, runEnd, "~")
            && (!StartsWith(text, runEnd, "~~") || StartsWith(text, runEnd + 1, Open));

        var startsWord = (position == markerEnd || char.IsWhiteSpace(text[position - 1]))
            && runEnd + 1 < text.Length
            && text[runEnd + 1] != '~'
            && !char.IsWhiteSpace(text[runEnd + 1]);

        return (endsInTilde && !startsWord) || text.IndexOf(Close, runEnd, StringComparison.Ordinal) < 0;
    }

    private static bool StartsWith(string text, int position, string marker)
        => text.AsSpan(position).StartsWith(marker, StringComparison.Ordinal);

    private readonly record struct Marker(int Start, int End, bool IsOpen, string Label, int DepthAfter);
}
