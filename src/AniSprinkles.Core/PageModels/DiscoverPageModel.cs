using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using AniSprinkles.Utilities;

namespace AniSprinkles.PageModels;

/// <summary>
/// Discover page (issue #15): public browse sections, no auth required. Search used to live
/// here behind a toolbar toggle; it moved to its own tab in #43 — see <see cref="SearchPageModel"/>.
/// Singleton, like the other tab page models — the rows double as the TTL cache: Discover data
/// changes slowly, so a visit does not fetch a row loaded within <see cref="RowTtl"/> and
/// pull-to-refresh is the explicit bypass. A flipped adult-content toggle also clears them, since it
/// changes both the query filters and which rows exist.
/// </summary>
public partial class DiscoverPageModel : ObservableObject
{
    private static readonly TimeSpan RowTtl = TimeSpan.FromMinutes(20);

    /// <summary>The same size View All pages by, which is also what the CI fixtures are recorded at.</summary>
    private const int SectionPerPage = 25;

    private readonly IAniListClient _aniListClient;
    private readonly IAuthService _authService;
    private readonly INavigationService _navigationService;
    private readonly IUserFeedback _feedback;
    private readonly ErrorReportService _errorReportService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DiscoverPageModel> _logger;
    private readonly EntryActionCoordinator _entryActions;
    private readonly ListOperationRunner _listOps;

    /// <summary>
    /// The DisplayAdultContent value every row is loaded and paged under (#118): never a live
    /// <c>AppSettings</c> read, or a commit landing mid-session would mix two policies on one page.
    /// Moved only by <see cref="ClearRows"/>, which empties every row at the same time.
    /// </summary>
    private bool _pinnedAdultContent;
    private bool _pinnedAuthenticated;

    /// <summary>False until the first load has read the settings the rows are loaded under.</summary>
    private bool _policyPinned;

    /// <summary>The rows on or just below the screen, as last reported by the view. Starts with the
    /// first one: the page opens on it, and only then is there a layout to report.</summary>
    private IReadOnlyList<DiscoverRow> _inRange = [];

    /// <summary>The running <see cref="LoadWantedRowsAsync"/>, or null when idle. Cancelled when the
    /// rows are cleared under it.</summary>
    private CancellationTokenSource? _activeLoop;
    private Task _loop = Task.CompletedTask;

    /// <summary>A reload that failed on a row still showing its old cards, waiting for its snackbar.</summary>
    private Exception? _keptCardsFailure;

    /// <summary>Re-renders the row cards when the title language moves under them (#127).</summary>
    private readonly TitleProjectionWatcher _titleProjections = new();

    /// <summary>True from the moment <see cref="LoadAsync"/> is entered until it finishes, which
    /// includes the auth read that runs before <c>IsBusy</c> is set. Load More checks this so no
    /// page can be fetched under a context the in-progress refresh is about to replace.</summary>
    private bool _refreshEvaluating;

    /// <summary>Counts the loads that raised <see cref="IsBusy"/>, so one that was replaced part-way
    /// does not lower it while its replacement is still running.</summary>
    private int _busyLoad;

    /// <summary>True while Discover is off screen: see <see cref="PauseLoading"/>.</summary>
    private bool _isPaused;

    public DiscoverPageModel(
        IAniListClient aniListClient,
        IAuthService authService,
        INavigationService navigationService,
        IUserFeedback feedback,
        IDialogService dialogs,
        ListEntryStatusFlow statusFlow,
        IUpNextOffer upNext,
        ErrorReportService errorReportService,
        TimeProvider timeProvider,
        ILogger<DiscoverPageModel> logger)
    {
        _aniListClient = aniListClient;
        _authService = authService;
        _navigationService = navigationService;
        _feedback = feedback;
        _errorReportService = errorReportService;
        _timeProvider = timeProvider;
        _logger = logger;
        _listOps = new ListOperationRunner(logger, feedback);

        // One row per section definition, in definition (= on-page) order. The 18+ rows always
        // exist but are neither shown nor requested unless the adult toggle is on.
        Rows = DiscoverSectionDefinitions.All
            .Select(definition => new DiscoverRow(
                definition,
                // Read from the field at call time, so clearing the rows moves them all onto the new
                // policy together.
                (page, _, ct) => DiscoverSectionFetch.PageAsync(
                    _aniListClient, _timeProvider, definition, _pinnedAdultContent, page, SectionPerPage, ct)))
            .ToList();

        // Shared long-press flows. A successful mutation is written back onto EVERY item showing
        // that media (the same anime can sit in several rows), keeping the chips and the
        // TTL-cached sections consistent without a refetch.
        _entryActions = new EntryActionCoordinator(aniListClient, errorReportService, dialogs, feedback, statusFlow, upNext, logger, new EntryActionHost
        {
            OpenDetailsAsync = entry => NavigateToMediaByIdAsync(entry.MediaId),
            OnEntrySavedInPlaceAsync = entry => { ApplyEntryToItems(entry); return Task.CompletedTask; },
            OnEntryStatusChangedAsync = entry => { ApplyEntryToItems(entry); return Task.CompletedTask; },
            OnEntryRemovedAsync = entry => { ClearEntryFromItems(entry.MediaId); return Task.CompletedTask; },
            SetErrorDetails = details => ErrorDetails = details,
        });
    }

    // ── Main page state ──────────────────────────────────────────────
    // Discover is public, so unlike Library there are no auth states:
    //   InitialLoading → Content | Error
    //   Content        → Content (a failed refresh keeps the old cards) | Error (only when a policy
    //                    change cleared every row and the reload then failed)
    //   Error          → InitialLoading (retry)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CurrentStateKey))]
    private PageState _currentState = PageState.InitialLoading;

    // StateContainer.CurrentState is typed as string; null/empty restores default children.
    public string? CurrentStateKey => CurrentState == PageState.Content ? null : CurrentState.ToString();

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _title = "Discover";

    /// <summary>True when the singleton already holds rows a new page instance can show immediately.</summary>
    public bool HasLoadedData => Rows.Any(row => row.HasItems);

    // ── Sections ─────────────────────────────────────────────────────

    /// <summary>One row per <see cref="DiscoverSectionDefinitions"/> entry, in on-page order.
    /// Fixed for the page model's life; rows hide themselves when they load empty.</summary>
    public IReadOnlyList<DiscoverRow> Rows { get; }

    /// <summary>Horizontal Load More for one row (the carousel's scroll threshold command).</summary>
    [RelayCommand]
    private Task LoadMoreSection(string? sectionKey)
    {
        var row = FindRow(sectionKey);
        if (row is null || !row.CanLoadMore)
        {
            return Task.CompletedTask;
        }

        // A refresh in flight may be about to replace this row or clear it, so a page fetched now would
        // be thrown away. Both flags are needed: IsBusy only goes up once the fetch starts, leaving the
        // auth read ahead of it as an open window.
        if (IsBusy || _refreshEvaluating)
        {
            return Task.CompletedTask;
        }

        return _listOps.RunAsync(
            $"Discover {row.Definition.Section} · Load More",
            "discover",
            (int)row.Definition.Section,
            () => row.LoadMoreAsync(),
            () => row.Items.Count);
    }

    // ── Error state ──────────────────────────────────────────────────

    [ObservableProperty]
    private string _errorTitle = string.Empty;

    [ObservableProperty]
    private string _errorSubtitle = string.Empty;

    [ObservableProperty]
    private string _errorIconGlyph = string.Empty;

    [ObservableProperty]
    private string _errorDetails = string.Empty;

    // ── Loading ──────────────────────────────────────────────────────
    // Rows load one at a time, in on-page order, and only while they are in range of the screen
    // (#236): AniList charges one rate-limit unit per row, batched into one request or not.

    public async Task LoadAsync(bool forceReload = false)
    {
        _isPaused = false;

        if (IsBusy)
        {
            // The load already running covers this one, unless the 18+ setting or the sign-in moved
            // since it began: someone can reach Settings and be back before the rows arrive.
            if (await ApplyPolicyAsync() && !_isPaused)
            {
                await LoadRowsWhileBusyAsync();
            }

            return;
        }

        if (_refreshEvaluating)
        {
            // Still ahead of the policy check, which will read the settings as they are now.
            return;
        }

        // _refreshEvaluating is raised before the FIRST await, unlike IsBusy which is only set
        // once the fetch actually starts. The auth read in LoadCoreAsync suspends while IsBusy is
        // still false, so a row near its threshold could start a Load More that sailed past
        // LoadMoreSection's IsBusy check and fetch under a policy about to be replaced.
        _refreshEvaluating = true;
        try
        {
            await LoadCoreAsync(forceReload);
        }
        finally
        {
            _refreshEvaluating = false;
        }

        // A range reported while the load was finishing was left for it to pick up.
        await LoadRowsInRangeAsync();
    }

    /// <summary>
    /// Brings the page in line with the title language, 18+ setting and sign-in as they are now.
    /// True when that cleared the rows.
    /// </summary>
    private async Task<bool> ApplyPolicyAsync()
    {
        // Ahead of the cache short-circuit in LoadCoreAsync: a title-language change has to reach the rows on
        // screen even when the TTL means no fetch runs (#127). Not marked as rendered again when a row
        // loads: rows load at different times, so one new row says nothing about the others.
        _titleProjections.RefreshIfTitleLanguageChanged(AllItems());

        // Two things invalidate the cached, viewer-relative rows:
        //  - an auth flip: mediaListEntry chips ride the results, so they must be refetched.
        //  - an adult-toggle flip: it changes both the query filters and which rows exist.
        // Every row is cleared rather than left to be replaced: one below the fold would otherwise keep
        // its 18+ cards until someone scrolled to it.
        // SearchPageModel runs the same check against its own results in OnAppearingAsync.
        var isAuthenticated = !string.IsNullOrWhiteSpace(await _authService.GetAccessTokenAsync());
        var displayAdult = AppSettings.DisplayAdultContent;
        var authChanged = isAuthenticated != _pinnedAuthenticated;
        var adultChanged = displayAdult != _pinnedAdultContent;
        var cleared = !_policyPinned || authChanged || adultChanged;
        if (cleared)
        {
            _logger.LogInformation(
                "Discover rows cleared (first={First}, authChanged={AuthChanged}, adultChanged={AdultChanged}).",
                !_policyPinned, authChanged, adultChanged);
            ClearRows(displayAdult, isAuthenticated);
        }

        if (!_inRange.Any(row => row.IsShown))
        {
            ResetRowsInRange();
        }

        return cleared;
    }

    private async Task LoadCoreAsync(bool forceReload)
    {
        await ApplyPolicyAsync();

        if (_isPaused)
        {
            // Left while the sign-in was being read. Coming back loads again.
            return;
        }

        var now = _timeProvider.GetUtcNow();
        foreach (var row in Rows)
        {
            // Age counts only here, on a visit. Checked on scroll too, it would reload a row under
            // someone reading it and drop the pages they had loaded sideways.
            if (forceReload || row.IsOlderThan(RowTtl, now))
            {
                row.MarkStale();
            }

            // A revisit retries a failed reload of cards still on screen, but not a row showing its own
            // Retry — unless nothing is showing at all.
            if (forceReload || row.HasItems || !HasLoadedData)
            {
                row.ResetFailure();
            }
        }

        if (NextWantedRow() is null && _activeLoop is null)
        {
            _logger.LogDebug("Discover rows on screen are fresh — skipping fetch.");
            CurrentState = PageState.Content;
            return;
        }

        await LoadRowsWhileBusyAsync();
    }

    private async Task LoadRowsWhileBusyAsync()
    {
        var load = ++_busyLoad;
        IsBusy = true;
        if (CurrentState == PageState.Error)
        {
            CurrentState = PageState.InitialLoading;
        }

        try
        {
            await LoadRowsInRangeAsync(partOfRefresh: true);
        }
        finally
        {
            if (load == _busyLoad)
            {
                IsBusy = false;
            }
        }
    }

    /// <summary>Takes the rows now on screen, or just below it, and loads the ones that need it.</summary>
    public Task SetRowsInRangeAsync(IReadOnlyList<DiscoverRow> rows)
    {
        _inRange = rows;
        return LoadRowsInRangeAsync();
    }

    /// <summary>
    /// Goes back to the first row, for when the page discards or rebuilds its content view: a new view
    /// opens at the top, and has no layout to report until it is on screen.
    /// </summary>
    public void ResetRowsInRange() => _inRange = [Rows[0]];

    /// <summary>
    /// Stops asking for more rows once Discover is off screen: each costs a rate-limit unit the page
    /// now showing may need. A row already requested still arrives, and the next
    /// <see cref="LoadAsync"/> carries on with the rows left in range.
    /// </summary>
    public void PauseLoading() => _isPaused = true;

    [RelayCommand]
    private Task RetryRow(string? sectionKey)
    {
        var row = FindRow(sectionKey);
        if (row is null)
        {
            return Task.CompletedTask;
        }

        row.ResetFailure();
        if (!_inRange.Contains(row))
        {
            _inRange = [.. _inRange, row];
        }

        return LoadRowsInRangeAsync();
    }

    private async Task LoadRowsInRangeAsync(bool partOfRefresh = false)
    {
        // A load still deciding its policy starts the loop itself, with the latest range.
        var blocked = _refreshEvaluating && !partOfRefresh && !IsBusy;
        if (blocked || !_policyPinned || (CurrentState == PageState.Error && !partOfRefresh))
        {
            return;
        }

        if (_activeLoop is null)
        {
            _activeLoop = new CancellationTokenSource();
            _loop = LoadWantedRowsAsync(_activeLoop);
        }

        await _loop;

        if (_keptCardsFailure is { } failure)
        {
            // Stale rows beat a blank page; pull-to-refresh is the retry path.
            _keptCardsFailure = null;
            await _feedback.ShowSnackbarAsync(
                (failure as AniListApiException)?.UserTitle ?? "Refresh failed. Showing cached sections.");
        }
    }

    /// <summary>
    /// The only place a row's first page is fetched. Asks for the next row again after each one, so a
    /// fling skips rows already passed and there is never more than one request waiting.
    /// </summary>
    private async Task LoadWantedRowsAsync(CancellationTokenSource loop)
    {
        var cancellationToken = loop.Token;
        try
        {
            while (!cancellationToken.IsCancellationRequested && NextWantedRow() is { } row)
            {
                try
                {
                    await row.LoadFirstPageAsync(_timeProvider, cancellationToken);
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    OnRowFailed(row, ex);
                    if (CurrentState == PageState.Error)
                    {
                        return;
                    }

                    continue;
                }

                if (!cancellationToken.IsCancellationRequested)
                {
                    CurrentState = PageState.Content;
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_activeLoop, loop))
            {
                _activeLoop = null;
            }
        }
    }

    private DiscoverRow? NextWantedRow()
        => _isPaused ? null : Rows.FirstOrDefault(row => _inRange.Contains(row) && row.WantsLoad);

    private void OnRowFailed(DiscoverRow row, Exception ex)
    {
        var apiEx = ex as AniListApiException;
        _errorReportService.Record(ex, $"Load Discover row {row.Definition.Section}");
        ErrorDetails = ex.Message;

        if (row.HasItems)
        {
            _keptCardsFailure ??= ex;
        }

        if (!HasLoadedData)
        {
            // Nothing to show, so the whole page says so, and the loop stops there.
            ErrorTitle = apiEx?.UserTitle ?? "Something Went Wrong";
            ErrorSubtitle = apiEx?.UserSubtitle ?? "An unexpected error occurred. Try again or check back later.";
            ErrorIconGlyph = apiEx?.IconGlyph ?? Glyphs.Regular.ErrorCircle24;
            CurrentState = PageState.Error;
        }
        else if (apiEx?.Kind is ApiErrorKind.RateLimited or ApiErrorKind.Network or ApiErrorKind.ServiceOutage)
        {
            // Every other row would fail too, so none of them is sent. With no connection each could
            // also take until the HTTP timeout, one after another.
            while (NextWantedRow() is { } next)
            {
                next.MarkFailed();
            }
        }
    }

    private void ClearRows(bool displayAdult, bool isAuthenticated)
    {
        _activeLoop?.Cancel();
        _activeLoop = null;
        _keptCardsFailure = null;

        // Pinned before any row is fetched, so page 1 and every page after it agree (#118).
        _policyPinned = true;
        _pinnedAdultContent = displayAdult;
        _pinnedAuthenticated = isAuthenticated;

        foreach (var row in Rows)
        {
            row.Clear(displayAdult);
        }
    }

    private DiscoverRow? FindRow(string? sectionKey) => Rows.FirstOrDefault(row => row.SectionKey == sectionKey);

    partial void OnCurrentStateChanged(PageState oldValue, PageState newValue)
        => _logger.LogInformation("PageState: {OldState} → {NewState} (key={StateKey})", oldValue, newValue, CurrentStateKey ?? "(null)");

    // ── Commands ─────────────────────────────────────────────────────

    [RelayCommand]
    private Task Refresh() => LoadAsync(forceReload: true);

    [RelayCommand]
    private Task RetryLoad() => LoadAsync(forceReload: true);

    [RelayCommand]
    private async Task NavigateToMedia(BrowseMediaItem? item)
    {
        var mediaId = item?.Node?.Id ?? 0;
        _logger.LogInformation("NAVTRACE Discover NavigateToMedia called with mediaId={MediaId}", mediaId);
        if (mediaId <= 0)
        {
            return;
        }

        await NavigateToMediaByIdAsync(mediaId);
    }

    private Task NavigateToMediaByIdAsync(int mediaId)
        => _navigationService.GoToAsync("media-details", animate: false, new Dictionary<string, object>
        {
            ["mediaId"] = mediaId,
        });

    /// <summary>Long-press entry point: full menu for on-list media, Add to list otherwise.</summary>
    [RelayCommand]
    private async Task ShowItemActions(BrowseMediaItem? item)
    {
        if (item?.Node is null)
        {
            return;
        }

        var token = await _authService.GetAccessTokenAsync();
        if (string.IsNullOrWhiteSpace(token))
        {
            await _feedback.ShowToastAsync("Sign in to manage your list.");
            return;
        }

        var entry = item.ToListEntry();
        if (item.Node.ListStatus is null)
        {
            await _entryActions.ShowAddToListAsync(entry);
        }
        else
        {
            await _entryActions.ShowEntryMenuAsync(entry);
        }
    }

    private void ApplyEntryToItems(MediaListEntry entry)
    {
        foreach (var item in AllItems().Where(i => i.Node?.Id == entry.MediaId))
        {
            item.ApplyListEntry(entry);
        }
    }

    private void ClearEntryFromItems(int mediaId)
    {
        foreach (var item in AllItems().Where(i => i.Node?.Id == mediaId))
        {
            item.ClearListEntry();
        }
    }

    private IEnumerable<BrowseMediaItem> AllItems() =>
        Rows.SelectMany(row => row.Items);

    [RelayCommand]
    private async Task ViewAll(string? sectionKey)
    {
        _logger.LogInformation("NAVTRACE Discover ViewAll called for section={Section}", sectionKey);
        if (string.IsNullOrEmpty(sectionKey))
        {
            return;
        }

        await _navigationService.GoToAsync("media-browse", animate: false, new Dictionary<string, object>
        {
            ["section"] = sectionKey,
        });
    }
}
