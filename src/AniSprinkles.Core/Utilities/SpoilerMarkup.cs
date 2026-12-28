using System.Text.RegularExpressions;

namespace AniSprinkles.Utilities;

/// <summary>One outermost spoiler. <see cref="Start"/> and <see cref="End"/> take in its markers.</summary>
/// <param name="Label">The author's label, or empty when there is none.</param>
internal readonly record struct SpoilerRegion(int Start, int End, string Label);

/// <summary>
/// Reads AniList's spoiler markup: <c>~!text!~</c>, <c>~!{Label} text!~</c>, and spoilers inside
/// spoilers. The one place that decides which markers belong together.
/// </summary>
internal static class SpoilerMarkup
{
    public const string Open = "~!";
    public const string Close = "!~";

    // AniList's own rule: a label follows the marker directly and holds no curly braces, angle
    // brackets or line breaks. Anything else in braces is part of the spoiler.
    private const string LabelPattern = @"\{(?<label>[^{}<>\r\n]*)\}";

    private static readonly Regex Marker = new("~!|!~", RegexOptions.Compiled);
    private static readonly Regex LeadingLabel = new(@"\G" + LabelPattern, RegexOptions.Compiled);
    private static readonly Regex MarkerWithLabel = new($"~!(?:{LabelPattern})?|!~", RegexOptions.Compiled);

    /// <summary>
    /// The outermost spoilers, in order. A spoiler runs to the marker that closes it, past any inside
    /// it. If it is never closed it runs to the last closing marker there is, because which marker the
    /// author forgot is unknowable and showing a spoiler is the worse mistake. A marker with no
    /// partner at all is ordinary text.
    /// </summary>
    public static List<SpoilerRegion> FindRegions(string text)
    {
        var regions = new List<SpoilerRegion>();
        var depth = 0;
        var start = 0;
        var lastClose = -1;

        foreach (Match marker in Marker.Matches(text))
        {
            if (marker.Value == Open)
            {
                if (depth == 0)
                {
                    start = marker.Index;
                    lastClose = -1;
                }

                depth++;
            }
            else if (depth > 0)
            {
                depth--;
                lastClose = marker.Index + Close.Length;
                if (depth == 0)
                {
                    regions.Add(CreateRegion(text, start, lastClose));
                }
            }
        }

        if (depth > 0 && lastClose >= 0)
        {
            regions.Add(CreateRegion(text, start, lastClose));
        }

        return regions;
    }

    /// <summary>How many spoilers are still open after <paramref name="text"/>.</summary>
    /// <param name="depth">How many were already open before it.</param>
    public static int DepthAfter(string text, int depth)
    {
        foreach (Match marker in Marker.Matches(text))
        {
            depth = marker.Value == Open ? depth + 1 : Math.Max(0, depth - 1);
        }

        return depth;
    }

    /// <summary>
    /// Takes the opening marker, and its label if it has one, off the front of
    /// <paramref name="text"/>, which has to start with that marker.
    /// </summary>
    public static string StripOpening(string text)
    {
        var label = LeadingLabel.Match(text, Open.Length);
        return text[(Open.Length + label.Length)..].TrimStart();
    }

    /// <summary>Replaces every marker, along with the label an opening one carries.</summary>
    public static string ReplaceMarkers(string text, string replacement)
        => MarkerWithLabel.Replace(text, replacement);

    private static SpoilerRegion CreateRegion(string text, int start, int end)
        => new(start, end, LeadingLabel.Match(text, start + Open.Length).Groups["label"].Value.Trim());
}
