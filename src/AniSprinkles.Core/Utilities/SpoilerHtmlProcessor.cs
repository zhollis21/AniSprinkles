using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace AniSprinkles.Utilities;

/// <summary>
/// Turns a character's or staff member's raw AniList text into HTML, with its spoilers hidden or
/// revealed.
/// <para>
/// Spoilers have to be found before <see cref="AniListMarkdownProcessor"/> runs, because it would
/// rewrite a label's own characters, and their chips written after it, because it would read a chip's
/// brackets as the start of a link. So a placeholder holds each spoiler's place in between.
/// </para>
/// </summary>
public static class SpoilerHtmlProcessor
{
    // Private-use characters, which nothing in the Markdown pass matches and no bio contains.
    // A hidden spoiler becomes PlaceholderStart + its index + PlaceholderEnd. When revealing, each
    // marker becomes a RevealedMarker rather than nothing, so the text either side of it cannot join
    // up into Markdown the author never wrote.
    private const char PlaceholderStart = '\uE000';
    private const char PlaceholderEnd = '\uE001';
    private const char RevealedMarker = '\uE002';

    private static readonly Regex Placeholder = new(
        $"{PlaceholderStart}([0-9]+){PlaceholderEnd}",
        RegexOptions.Compiled);

    private static readonly Regex ReservedCharacters = new(
        $"[{PlaceholderStart}{PlaceholderEnd}{RevealedMarker}]",
        RegexOptions.Compiled);

    public static string Process(string? raw, bool reveal)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var text = ReservedCharacters.Replace(raw, string.Empty);
        var regions = SpoilerMarkup.FindRegions(text);

        var prepared = new StringBuilder();
        var position = 0;
        for (var i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            prepared.Append(text, position, region.Start - position);
            prepared.Append(reveal
                ? SpoilerMarkup.ReplaceMarkers(text[region.Start..region.End], RevealedMarker.ToString())
                : string.Create(CultureInfo.InvariantCulture, $"{PlaceholderStart}{i}{PlaceholderEnd}"));
            position = region.End;
        }

        prepared.Append(text, position, text.Length - position);

        var html = AniListMarkdownProcessor.Process(prepared.ToString());

        return reveal
            ? html.Replace(RevealedMarker.ToString(), string.Empty, StringComparison.Ordinal)
            : Placeholder.Replace(
                html,
                match => Chip(regions[int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture)].Label));
    }

    public static bool ContainsSpoilers(string? raw)
        => !string.IsNullOrEmpty(raw) && SpoilerMarkup.FindRegions(raw).Count > 0;

    /// <summary>
    /// Stands in for the whole spoiler as a single small inline chip instead of a long block bar. A
    /// long bar fragments the surrounding paragraph into a "censored document" look; a compact tag
    /// preserves the shape of the prose so the reader can still scan around it. The author's label
    /// says what would be spoiled, so it is the chip's text when there is one.
    /// </summary>
    private static string Chip(string label)
    {
        // Decoded first so a label AniList already escaped isn't escaped twice.
        var text = label.Length == 0 ? "spoiler" : WebUtility.HtmlEncode(WebUtility.HtmlDecode(label));
        return $"<span style=\"color:#FF6B9D\">[{text}]</span>";
    }
}
