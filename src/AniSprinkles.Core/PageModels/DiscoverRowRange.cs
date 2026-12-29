namespace AniSprinkles.PageModels;

/// <summary>
/// Decides which Discover rows are close enough to the screen to load (#236). Every row costs one
/// unit of AniList's rate limit, so nothing further away is fetched. Pure arithmetic, kept out of the
/// view so it can be tested.
/// </summary>
public static class DiscoverRowRange
{
    /// <summary>
    /// How far below the visible area a row starts loading, in device-independent units. A row is
    /// about 342 tall, so this hides most of the load without fetching a whole extra row on opening.
    /// </summary>
    public const double LookAhead = 150;

    /// <summary>The rows of <paramref name="rows"/> that are on screen or within <see cref="LookAhead"/> below it.</summary>
    /// <param name="rows">Each laid-out row with its position inside the scrolled content.</param>
    /// <param name="scrollY">The scroll offset.</param>
    /// <param name="viewportHeight">The height of the visible area; zero before the first layout.</param>
    public static IReadOnlyList<DiscoverRow> InRange(
        IEnumerable<(DiscoverRow Row, double Top, double Height)> rows, double scrollY, double viewportHeight)
    {
        if (viewportHeight <= 0)
        {
            return [];
        }

        var bottom = scrollY + viewportHeight + LookAhead;
        return rows
            .Where(r => r.Height > 0 && r.Top < bottom && r.Top + r.Height > scrollY)
            .Select(r => r.Row)
            .ToList();
    }
}
