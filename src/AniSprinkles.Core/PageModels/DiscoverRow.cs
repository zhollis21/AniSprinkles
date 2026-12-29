using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AniSprinkles.PageModels;

public enum DiscoverRowState
{
    /// <summary>Nothing fetched yet; loads when it nears the screen.</summary>
    NotLoaded,

    Loading,

    Loaded,

    /// <summary>The load failed. Not attempted again until <see cref="DiscoverRow.ResetFailure"/>.</summary>
    Failed,
}

/// <summary>
/// One Discover row: a <see cref="DiscoverSectionDefinition"/> plus the
/// <see cref="PaginatedSection{T}"/> holding its items, wrapped with the observable surface the row
/// template binds to. Each row fetches its own first page when it nears the screen (#236) and then
/// pages itself horizontally, both through BrowseAnime, so a row nobody scrolls to costs nothing.
/// </summary>
public sealed partial class DiscoverRow : ObservableObject
{
    private readonly PaginatedSection<BrowseMediaItem> _section;
    private readonly PaginatedSection<BrowseMediaItem>.FetchPageDelegate _fetchPage;

    private int _generation;
    private bool _isStale;
    private DateTimeOffset _loadedUtc;

    public DiscoverRow(DiscoverSectionDefinition definition, PaginatedSection<BrowseMediaItem>.FetchPageDelegate fetchPage)
    {
        Definition = definition;
        IsPermitted = definition.AdultFilter is not true;
        _fetchPage = fetchPage;
        _section = new PaginatedSection<BrowseMediaItem>(
            definition.Sort,
            fetchPage,
            item => item.Node?.Id ?? 0,
            StampBadges);
        _section.Changed += NotifySurface;
    }

    public DiscoverSectionDefinition Definition { get; }

    /// <summary>The <see cref="DiscoverSection"/> enum name — the View All route param and the Load More command param.</summary>
    public string SectionKey => Definition.Section.ToString();

    public string HeaderGlyph => Definition.Section switch
    {
        DiscoverSection.Airing => Glyphs.Regular.CalendarPlay24,
        DiscoverSection.Trending => Glyphs.Regular.ArrowTrending24,
        DiscoverSection.Top => Glyphs.Regular.Trophy24,
        DiscoverSection.TopMovies => Glyphs.Regular.MoviesAndTv24,
        DiscoverSection.AllTimePopular => Glyphs.Regular.People24,
        DiscoverSection.Upcoming => Glyphs.Regular.CalendarClock24,
        DiscoverSection.PopularAdult => Glyphs.Regular.EyeOff24,
        DiscoverSection.TopRatedAdult => Glyphs.Regular.Star24,
        _ => Glyphs.Regular.MoviesAndTv24,
    };

    public ObservableCollection<BrowseMediaItem> Items => _section.Items;

    public DiscoverRowState State { get; private set; }

    /// <summary>
    /// False for the 18+ rows while adult content is off. Such a row is neither shown nor requested,
    /// and nothing else stops its results being downloaded.
    /// </summary>
    public bool IsPermitted { get; private set; }

    public bool HasItems => Items.Count > 0;

    /// <summary>A row still to load holds its place on the page, so there is something to scroll to.
    /// One that loaded with nothing in it hides.</summary>
    public bool IsShown => IsPermitted && (HasItems || State != DiscoverRowState.Loaded);

    public bool IsPlaceholder => !HasItems && State is DiscoverRowState.NotLoaded or DiscoverRowState.Loading;

    public bool NeedsRetry => !HasItems && State == DiscoverRowState.Failed;

    public bool IsLoadingMore => _section.IsLoadingMore;

    public bool CanLoadMore => State != DiscoverRowState.Loading && _section.CanLoadMore;

    /// <summary>Whether nearing the screen should fetch this row's first page.</summary>
    public bool WantsLoad => IsPermitted && State switch
    {
        DiscoverRowState.NotLoaded => true,
        DiscoverRowState.Loaded => _isStale,
        _ => false,
    };

    public bool IsOlderThan(TimeSpan age, DateTimeOffset now)
        => State == DiscoverRowState.Loaded && now - _loadedUtc >= age;

    /// <summary>
    /// Fetches page 1 and replaces the row's items with it. Items already on screen stay until the new
    /// page arrives, and a failure keeps them. The result is dropped if <see cref="Clear"/> ran
    /// meanwhile, since it was asked for under a policy that no longer applies.
    /// </summary>
    public async Task LoadFirstPageAsync(TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var generation = _generation;
        var previous = State;
        SetState(DiscoverRowState.Loading);

        try
        {
            var (items, pageInfo) = await _fetchPage(1, Definition.Sort, cancellationToken).ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }

            // Ahead of Seed, which notifies: a row that came back empty must not be announced as
            // still loading. Seeding also drops any Load More in flight.
            State = DiscoverRowState.Loaded;
            _isStale = false;
            _loadedUtc = timeProvider.GetUtcNow();
            _section.Seed(items, pageInfo);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (generation == _generation)
            {
                SetState(previous);
            }

            throw;
        }
        catch
        {
            if (generation == _generation)
            {
                MarkFailed();
            }

            throw;
        }
    }

    /// <summary>Stops the row loading on its own until <see cref="ResetFailure"/>.</summary>
    public void MarkFailed() => SetState(DiscoverRowState.Failed);

    /// <summary>Lets a failed row load again: the user tapped Retry, pulled to refresh, or came back.</summary>
    public void ResetFailure()
    {
        if (State != DiscoverRowState.Failed)
        {
            return;
        }

        _isStale = HasItems;
        SetState(HasItems ? DiscoverRowState.Loaded : DiscoverRowState.NotLoaded);
    }

    /// <summary>
    /// Reload the next time the row nears the screen, keeping its items until then. One that loaded
    /// empty takes its place on the page again, since a hidden row never nears the screen.
    /// </summary>
    public void MarkStale()
    {
        if (State == DiscoverRowState.Loaded && !HasItems)
        {
            SetState(DiscoverRowState.NotLoaded);
            return;
        }

        _isStale = true;
    }

    /// <summary>Drops everything, including a fetch in flight, and applies the 18+ policy the row will load under.</summary>
    public void Clear(bool displayAdultContent)
    {
        _generation++;
        _isStale = false;
        State = DiscoverRowState.NotLoaded;
        IsPermitted = displayAdultContent || Definition.AdultFilter is not true;
        _section.Reset();
    }

    public Task LoadMoreAsync(CancellationToken cancellationToken = default) => _section.LoadMoreAsync(cancellationToken);

    private void SetState(DiscoverRowState state)
    {
        State = state;
        NotifySurface();
    }

    private void NotifySurface()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsShown));
        OnPropertyChanged(nameof(IsPlaceholder));
        OnPropertyChanged(nameof(NeedsRetry));
        OnPropertyChanged(nameof(IsLoadingMore));
    }

    /// <summary>Stamps each card's metric badge with the section's sort metric (sort-metric rule).</summary>
    private void StampBadges(IReadOnlyList<BrowseMediaItem> added, string sort)
    {
        foreach (var item in added)
        {
            item.MetricBadge = MediaMetricBadges.ForMediaSort(item.Node, sort);
        }
    }
}
