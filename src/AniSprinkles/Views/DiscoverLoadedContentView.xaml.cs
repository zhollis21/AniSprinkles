using AniSprinkles.Utilities;

namespace AniSprinkles.Views;

public partial class DiscoverLoadedContentView : ContentView, IScrollsToTop
{
    // Re-tapping the Discover tab at its root (#200). Animated: the page is a handful of carousel rows,
    // so the scroll is short. Fire-and-forget is fine, since ScrollToAsync only completes the animation.
    public void ScrollToTop() => _ = ContentScrollView.ScrollToAsync(0, 0, animated: true);

    // The long-press hook and the search-field focus subscription that used to live here went to
    // SearchPage with the search itself (#43). The section carousels attach their own long-press
    // inside DiscoverSectionView.
    public DiscoverLoadedContentView()
    {
        InitializeComponent();
    }

    // Only the rows near the screen load (#236). Positions move when the page scrolls, when it is
    // resized or rotated, and when a row above hides, so each of those reports again.
    private IReadOnlyList<DiscoverRow> _reported = [];

    private void OnScrolled(object? sender, ScrolledEventArgs e) => ReportRowsInRange();

    private void OnLayoutChanged(object? sender, EventArgs e) => ReportRowsInRange();

    private async void ReportRowsInRange()
    {
        if (BindingContext is not DiscoverPageModel model)
        {
            return;
        }

        var rows = DiscoverRowRange.InRange(LaidOutRows(), ContentScrollView.ScrollY, ContentScrollView.Height);
        if (rows.Count == 0 || rows.SequenceEqual(_reported))
        {
            return;
        }

        _reported = rows;
        await model.SetRowsInRangeAsync(rows);
    }

    private IEnumerable<(DiscoverRow Row, double Top, double Height)> LaidOutRows()
    {
        foreach (var child in RowsHost.Children)
        {
            if (child is View { IsVisible: true, BindingContext: DiscoverRow row } view)
            {
                yield return (row, view.Y, view.Height);
            }
        }
    }
}
