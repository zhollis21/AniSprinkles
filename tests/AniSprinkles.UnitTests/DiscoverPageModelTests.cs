using AniSprinkles.Services.Abstractions;
using AniSprinkles.UnitTests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AniSprinkles.UnitTests;

/// <summary>
/// Discover's row loading (#236) and the paging interlock from PR #116's last round. AniList charges
/// one rate-limit unit per row fetched, so most of these count requests: a row that is off screen, or
/// not allowed by the 18+ setting, must not be one.
/// </summary>
[NonParallelizable]
public class DiscoverPageModelTests
{
    public DiscoverPageModelTests()
    {
        TestDataBuilder.ResetAppSettings();

        // The app's own default; the reset turns it on.
        AppSettings.DisplayAdultContent = false;
    }

    // ── What gets requested ──────────────────────────────────────────

    [Test]
    public async Task Opening_LoadsTheFirstRow_ThenOneRequestPerRowInRange()
    {
        var harness = new Harness();

        await harness.Model.LoadAsync();
        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing]));
        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Content));
        Assert.That(harness.Model.IsBusy, Is.False);

        await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top);

        Assert.That(
            harness.Requests,
            Is.EqualTo([DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top]));
        Assert.That(harness.Row(DiscoverSection.TopMovies).IsPlaceholder, Is.True);
        Assert.That(harness.Row(DiscoverSection.TopMovies).IsShown, Is.True);
    }

    [Test]
    public async Task ScrollingBackOverLoadedRows_RequestsNothing()
    {
        var harness = await Harness.OpenedAsync();
        harness.Requests.Clear();

        await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending);

        Assert.That(harness.Requests, Is.Empty);
    }

    [Test]
    public async Task AdultRows_AreNeverRequestedOrShown_WhileAdultContentIsOff()
    {
        var harness = new Harness();

        await harness.Model.LoadAsync();
        await harness.ReportRangeAsync(Enum.GetValues<DiscoverSection>());

        Assert.That(harness.Requests, Does.Not.Contain(DiscoverSection.PopularAdult));
        Assert.That(harness.Requests, Does.Not.Contain(DiscoverSection.TopRatedAdult));
        Assert.That(harness.AdultFilters, Is.All.EqualTo(false));
        Assert.That(harness.Row(DiscoverSection.PopularAdult).IsShown, Is.False);
        Assert.That(harness.Row(DiscoverSection.TopRatedAdult).IsShown, Is.False);
    }

    [Test]
    public async Task AdultRows_LoadLikeAnyOther_WhileAdultContentIsOn()
    {
        AppSettings.DisplayAdultContent = true;
        var harness = new Harness();

        await harness.Model.LoadAsync();
        await harness.ReportRangeAsync(DiscoverSection.PopularAdult, DiscoverSection.TopRatedAdult);

        Assert.That(
            harness.Requests,
            Is.EqualTo([DiscoverSection.Airing, DiscoverSection.PopularAdult, DiscoverSection.TopRatedAdult]));
        Assert.That(harness.AdultFilters, Is.EqualTo(new bool?[] { null, true, true }));
    }

    [Test]
    public async Task AFling_SkipsRowsAlreadyPassed()
    {
        var harness = await Harness.OpenedAsync();
        harness.Requests.Clear();

        // Top Movies is on its way when the fling carries the page to the bottom.
        var gate = harness.HoldNext(DiscoverSection.TopMovies);
        var scrolling = harness.ReportRangeAsync(DiscoverSection.TopMovies, DiscoverSection.AllTimePopular);
        await gate.Requested;
        var atBottom = harness.ReportRangeAsync(DiscoverSection.Upcoming);
        gate.Release();
        await Task.WhenAll(scrolling, atBottom);

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.TopMovies, DiscoverSection.Upcoming]));
    }

    // ── Refresh and freshness ────────────────────────────────────────

    [Test]
    public async Task Refresh_RequestsOnlyRowsInRange_AndTheRestWhenReached()
    {
        var harness = await Harness.OpenedAsync();
        await harness.ReportRangeAsync(DiscoverSection.Upcoming);
        await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top);
        harness.Requests.Clear();

        await harness.Model.RefreshCommand.ExecuteAsync(null);

        Assert.That(
            harness.Requests,
            Is.EqualTo([DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top]));
        Assert.That(harness.Row(DiscoverSection.Upcoming).HasItems, Is.True);

        harness.Requests.Clear();
        await harness.ReportRangeAsync(DiscoverSection.Upcoming);
        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Upcoming]));
    }

    [Test]
    public async Task ARevisit_ReloadsOnlyRowsPastTheirOwnAge()
    {
        var harness = await Harness.OpenedAsync();
        harness.Clock.Advance(TimeSpan.FromMinutes(15));
        await harness.ReportRangeAsync(DiscoverSection.Top, DiscoverSection.TopMovies);
        harness.Clock.Advance(TimeSpan.FromMinutes(6));
        harness.Requests.Clear();

        await harness.Model.LoadAsync();

        // Top is 21 minutes old; Top Movies is 6.
        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Top]));
    }

    [Test]
    public async Task ARevisitWithinTheAge_RequestsNothing()
    {
        var harness = await Harness.OpenedAsync();
        harness.Clock.Advance(TimeSpan.FromMinutes(19));
        harness.Requests.Clear();

        await harness.Model.LoadAsync();

        Assert.That(harness.Requests, Is.Empty);
        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Content));
    }

    // ── Policy changes ───────────────────────────────────────────────

    [Test]
    public async Task TurningAdultContentOff_ClearsEveryRow_BeforeReloadingTheOnesInRange()
    {
        AppSettings.DisplayAdultContent = true;
        var harness = await Harness.OpenedAsync();
        await harness.ReportRangeAsync(DiscoverSection.PopularAdult);
        await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top);

        AppSettings.DisplayAdultContent = false;
        var gate = harness.HoldNext(DiscoverSection.Airing);
        var reload = harness.Model.LoadAsync();
        await gate.Requested;

        Assert.That(harness.Model.Rows.Where(r => r.HasItems), Is.Empty);
        Assert.That(harness.Row(DiscoverSection.PopularAdult).IsShown, Is.False);

        harness.AdultFilters.Clear();
        gate.Release();
        await reload;

        Assert.That(harness.AdultFilters, Is.EqualTo(new bool?[] { false, false }));
        Assert.That(harness.Row(DiscoverSection.Airing).HasItems, Is.True);
    }

    [Test]
    public async Task SigningOut_ClearsEveryRow()
    {
        var harness = await Harness.OpenedAsync();
        harness.Requests.Clear();
        harness.Token = null;

        var gate = harness.HoldNext(DiscoverSection.Airing);
        var reload = harness.Model.LoadAsync();
        await gate.Requested;

        Assert.That(harness.Model.Rows.Where(r => r.HasItems), Is.Empty);
        gate.Release();
        await reload;
        Assert.That(
            harness.Requests,
            Is.EqualTo([DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top]));
    }

    [Test]
    public async Task ARowThatArrivesAfterThePolicyChanged_IsDropped()
    {
        AppSettings.DisplayAdultContent = true;
        var harness = await Harness.OpenedAsync();

        var old = harness.HoldNext(DiscoverSection.TopMovies, itemId: 777);
        var scrolling = harness.ReportRangeAsync(DiscoverSection.TopMovies);
        await old.Requested;

        AppSettings.DisplayAdultContent = false;
        await harness.Model.LoadAsync();
        old.Release();
        await scrolling;

        var items = harness.Row(DiscoverSection.TopMovies).Items.Select(i => i.Node?.Id);
        Assert.That(items, Is.Not.Empty.And.Not.Contains(777));
        Assert.That(harness.AdultFilters[^1], Is.EqualTo(false));
    }

    [Test]
    public async Task APolicyChangeWhoseReloadFails_ShowsTheErrorPage()
    {
        var harness = await Harness.OpenedAsync();
        harness.Fail(new AniListApiException(ApiErrorKind.Network, "offline"));
        AppSettings.DisplayAdultContent = true;

        await harness.Model.LoadAsync();

        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Error));
        Assert.That(harness.Model.Rows.Where(r => r.HasItems), Is.Empty);
    }

    [Test]
    public async Task RetryingAfterTheViewWasDiscarded_LoadsTheTop_NotWhereItWasScrolledTo()
    {
        var harness = await Harness.OpenedAsync();
        await harness.ReportRangeAsync(DiscoverSection.Upcoming);
        harness.Fail(new AniListApiException(ApiErrorKind.Network, "offline"));
        AppSettings.DisplayAdultContent = true;
        await harness.Model.LoadAsync();
        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Error));

        // The page drops its content view when the error page takes over.
        harness.Model.ResetRowsInRange();
        harness.Fail(null);
        harness.Requests.Clear();
        await harness.Model.RetryLoadCommand.ExecuteAsync(null);

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing]));
    }

    [Test]
    public async Task ARebuiltPage_DoesNotReloadAnOldRowFurtherDown()
    {
        var harness = await Harness.OpenedAsync();
        await harness.ReportRangeAsync(DiscoverSection.Upcoming);
        harness.Clock.Advance(TimeSpan.FromMinutes(21));
        harness.Requests.Clear();

        harness.Model.ResetRowsInRange();
        await harness.Model.LoadAsync();

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing]));
    }

    [Test]
    public async Task APolicyChangeDuringARefresh_StaysBusyUntilTheReplacementArrives()
    {
        var harness = await Harness.OpenedAsync();
        var old = harness.HoldNext(DiscoverSection.Airing);
        var refreshing = harness.Model.RefreshCommand.ExecuteAsync(null);

        AppSettings.DisplayAdultContent = true;
        var replacement = harness.HoldNext(DiscoverSection.Airing);
        var returning = harness.Model.LoadAsync();
        old.Release();

        Assert.That(() => harness.Model.IsBusy, Is.True.After(200));

        replacement.Release();
        await Task.WhenAll(refreshing, returning);
        Assert.That(harness.Model.IsBusy, Is.False);
    }

    // ── Leaving the page ─────────────────────────────────────────────

    [Test]
    public async Task LeavingMidLoad_SendsNoMoreRows_AndComingBackCarriesOn()
    {
        var harness = new Harness();
        await harness.Model.LoadAsync();
        var trending = harness.HoldNext(DiscoverSection.Trending);
        var loading = harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top);

        harness.Model.PauseLoading();
        trending.Release();
        await loading;

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing, DiscoverSection.Trending]));
        Assert.That(harness.Row(DiscoverSection.Trending).HasItems, Is.True);

        await harness.Model.LoadAsync();

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top]));
    }

    [Test]
    public async Task ComingBackBeforeTheRowArrives_CarriesOnWithTheRest()
    {
        var harness = await Harness.OpenedAsync();
        harness.Requests.Clear();
        var airing = harness.HoldNext(DiscoverSection.Airing);
        var refreshing = harness.Model.RefreshCommand.ExecuteAsync(null);

        harness.Model.PauseLoading();
        await harness.Model.LoadAsync();
        airing.Release();
        await refreshing;

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top]));
    }

    [Test]
    public async Task LeavingBeforeAnythingIsRequested_SendsNothing_AndDoesNotClaimToBeLoaded()
    {
        var harness = new Harness();
        var auth = harness.GateNextAuthRead();
        var opening = harness.Model.LoadAsync();

        harness.Model.PauseLoading();
        auth.Release();
        await opening;

        Assert.That(harness.Requests, Is.Empty);
        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.InitialLoading));

        await harness.Model.LoadAsync();

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing]));
        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Content));
    }

    // ── Failures ─────────────────────────────────────────────────────

    [Test]
    public async Task OpeningFails_WithNothingCached_ShowsTheErrorPage_AndRetryRecovers()
    {
        var harness = new Harness();
        harness.Fail(new AniListApiException(ApiErrorKind.ServiceOutage, "down"));

        await harness.Model.LoadAsync();

        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Error));
        Assert.That(harness.Model.ErrorTitle, Is.EqualTo("AniList is Down"));
        Assert.That(harness.Feedback.Snackbars, Is.Empty);
        Assert.That(harness.Requests, Has.Count.EqualTo(1));

        harness.Fail(null);
        await harness.Model.RetryLoadCommand.ExecuteAsync(null);

        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Content));
        Assert.That(harness.Row(DiscoverSection.Airing).HasItems, Is.True);
    }

    [Test]
    public async Task ComingBackToTheErrorPage_TriesAgain()
    {
        var harness = new Harness();
        harness.Fail(new AniListApiException(ApiErrorKind.Network, "offline"));
        await harness.Model.LoadAsync();

        harness.Fail(null);
        await harness.Model.LoadAsync();

        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Content));
    }

    [Test]
    public async Task ARefreshThatFails_KeepsEveryCard_AndShowsOneSnackbar()
    {
        // Stale rows beat a blank page; the snackbar is the only failure signal.
        var harness = await Harness.OpenedAsync();

        harness.Fail(new AniListApiException(ApiErrorKind.Network, "offline"));
        await harness.Model.LoadAsync(forceReload: true);

        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Content));
        Assert.That(harness.Feedback.Snackbars, Is.EqualTo(["No Internet Connection"]));
        Assert.That(harness.Row(DiscoverSection.Airing).HasItems, Is.True);
        Assert.That(harness.Row(DiscoverSection.Airing).NeedsRetry, Is.False);
    }

    [Test]
    public async Task AReloadThatFailed_IsNotRetriedOnScroll_ButIsOnARevisit()
    {
        var harness = await Harness.OpenedAsync();
        harness.Fail(new AniListApiException(ApiErrorKind.Network, "offline"));
        await harness.Model.LoadAsync(forceReload: true);
        harness.Fail(null);
        harness.Requests.Clear();

        await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending);
        Assert.That(harness.Requests, Is.Empty);

        await harness.Model.LoadAsync();
        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing, DiscoverSection.Trending]));
    }

    [Test]
    public async Task ARowThatFails_OffersRetry_AndLoadsAgainOnlyWhenAsked()
    {
        var harness = await Harness.OpenedAsync();
        harness.Fail(new AniListApiException(ApiErrorKind.Network, "offline"));
        await harness.ReportRangeAsync(DiscoverSection.TopMovies);

        var row = harness.Row(DiscoverSection.TopMovies);
        Assert.That(row.NeedsRetry, Is.True);
        Assert.That(row.IsPlaceholder, Is.False);
        Assert.That(harness.Model.CurrentState, Is.EqualTo(PageState.Content));
        Assert.That(harness.Feedback.Snackbars, Is.Empty);

        harness.Fail(null);
        harness.Requests.Clear();
        await harness.ReportRangeAsync(DiscoverSection.TopMovies, DiscoverSection.Top);
        await harness.Model.LoadAsync();
        Assert.That(harness.Requests, Is.Empty);

        await harness.Model.RetryRowCommand.ExecuteAsync(row.SectionKey);
        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.TopMovies]));
        Assert.That(row.HasItems, Is.True);
        Assert.That(row.NeedsRetry, Is.False);
    }

    [Test]
    public async Task ARateLimit_MarksTheOtherRowsInRangeFailed_WithoutSendingThem()
    {
        var harness = await Harness.OpenedAsync();
        harness.Fail(new AniListApiException(ApiErrorKind.RateLimited, "slow down"));
        harness.Requests.Clear();

        await harness.ReportRangeAsync(DiscoverSection.TopMovies, DiscoverSection.AllTimePopular);

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.TopMovies]));
        Assert.That(harness.Row(DiscoverSection.AllTimePopular).NeedsRetry, Is.True);
    }

    [Test]
    public async Task ARowThatLoadsEmpty_Hides()
    {
        var harness = await Harness.OpenedAsync();
        harness.Empty.Add(DiscoverSection.Upcoming);

        await harness.ReportRangeAsync(DiscoverSection.Upcoming);

        Assert.That(harness.Row(DiscoverSection.Upcoming).IsShown, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ARowThatLoadedEmpty_ComesBack_OnARefreshOrOnceItsAgeIsUp(bool refresh)
    {
        var harness = new Harness();
        harness.Empty.Add(DiscoverSection.Trending);
        await harness.Model.LoadAsync();
        await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top);
        Assert.That(harness.Row(DiscoverSection.Trending).IsShown, Is.False);

        // The view only reports rows it can see, so a hidden one has to be shown again to be asked for.
        await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Top);
        harness.Empty.Clear();
        if (refresh)
        {
            await harness.Model.RefreshCommand.ExecuteAsync(null);
        }
        else
        {
            harness.Clock.Advance(TimeSpan.FromMinutes(21));
            await harness.Model.LoadAsync();
        }

        Assert.That(harness.Row(DiscoverSection.Trending).IsPlaceholder, Is.True);
        await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top);
        Assert.That(harness.Row(DiscoverSection.Trending).HasItems, Is.True);
    }

    [Test]
    public async Task ScrollingAfterTheAgeIsUp_LeavesTheRowsBeingReadAlone()
    {
        var harness = await Harness.OpenedAsync();
        await harness.Model.LoadMoreSectionCommand.ExecuteAsync(nameof(DiscoverSection.Top));
        var cards = harness.Row(DiscoverSection.Top).Items.Count;
        harness.Clock.Advance(TimeSpan.FromMinutes(21));
        harness.Requests.Clear();

        await harness.ReportRangeAsync(DiscoverSection.Trending, DiscoverSection.Top, DiscoverSection.TopMovies);

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.TopMovies]));
        Assert.That(harness.Row(DiscoverSection.Top).Items, Has.Count.EqualTo(cards));
    }

    [TestCase(ApiErrorKind.Network)]
    [TestCase(ApiErrorKind.ServiceOutage)]
    public async Task ARefreshWithNoConnection_TriesOneRow_NotEveryRow(ApiErrorKind kind)
    {
        // Each attempt can take until the HTTP timeout, and they run one after another.
        var harness = await Harness.OpenedAsync();
        harness.Requests.Clear();
        harness.Fail(new AniListApiException(kind, "scripted"));

        await harness.Model.RefreshCommand.ExecuteAsync(null);

        Assert.That(harness.Requests, Is.EqualTo([DiscoverSection.Airing]));
        Assert.That(harness.Row(DiscoverSection.Top).HasItems, Is.True);
        Assert.That(harness.Model.IsBusy, Is.False);
    }

    [Test]
    public async Task AReloadThatFailedOffScreen_ReloadsTheWholeRangeOnReturn()
    {
        // The page keeps its layout when the failure lands while it is not showing, so the view has no
        // change to report: the rows it last reported must still be the ones in range.
        var harness = await Harness.OpenedAsync();
        harness.Fail(new AniListApiException(ApiErrorKind.Network, "offline"));
        AppSettings.DisplayAdultContent = true;
        await harness.Model.LoadAsync();

        harness.Fail(null);
        harness.Requests.Clear();
        await harness.Model.LoadAsync();

        Assert.That(
            harness.Requests,
            Is.EqualTo([DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top]));
    }

    [Test]
    public async Task ARefreshWhileEveryRowInRangeIsLoading_StaysBusyUntilTheyArrive()
    {
        // The pull-to-refresh spinner is bound to IsBusy, and only lets go when it falls.
        var harness = await Harness.OpenedAsync();
        var gate = harness.HoldNext(DiscoverSection.TopMovies);
        var scrolling = harness.ReportRangeAsync(DiscoverSection.TopMovies);
        await gate.Requested;

        var refresh = harness.Model.RefreshCommand.ExecuteAsync(null);
        Assert.That(harness.Model.IsBusy, Is.True);

        gate.Release();
        await Task.WhenAll(scrolling, refresh);
        Assert.That(harness.Model.IsBusy, Is.False);
    }

    [Test]
    public async Task ARangeReportedBeforeTheFirstLoad_RequestsNothing()
    {
        // The 18+ setting has not been read yet, so nothing may go out under a default.
        var harness = new Harness();

        await harness.ReportRangeAsync(Enum.GetValues<DiscoverSection>());

        Assert.That(harness.Requests, Is.Empty);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("999")]
    [TestCase("NotASection")]
    public async Task AnUnknownRowKey_DoesNothing(string? key)
    {
        var harness = await Harness.OpenedAsync();
        harness.Requests.Clear();

        await harness.Model.RetryRowCommand.ExecuteAsync(key);
        await harness.Model.LoadMoreSectionCommand.ExecuteAsync(key);

        Assert.That(harness.Requests, Is.Empty);
    }

    // ── Load More ────────────────────────────────────────────────────

    [Test]
    public async Task LoadMore_WhileARefreshIsStillReadingAuth_IsRefused()
    {
        // #116 round 6. LoadMoreSection's guard covered only the window after IsBusy went up, but
        // LoadCoreAsync awaits the auth read BEFORE setting it. A row near its scroll threshold
        // could start a Load More inside that suspension, under a policy about to be replaced.
        var harness = await Harness.OpenedAsync();
        var row = harness.Model.Rows.First(r => r.CanLoadMore);
        Assert.That(harness.Model.IsBusy, Is.False);

        // Second refresh, held at the auth read — before IsBusy goes up.
        var authGate = harness.GateNextAuthRead();
        var refresh = harness.Model.LoadAsync(forceReload: true);
        await authGate.Requested;
        Assert.That(harness.Model.IsBusy, Is.False);

        harness.Requests.Clear();
        await harness.Model.LoadMoreSectionCommand.ExecuteAsync(row.SectionKey);
        Assert.That(harness.Requests, Is.Empty);

        authGate.Release();
        await refresh;
    }

    [Test]
    public async Task LoadMore_WhileThatRowIsReloading_IsRefused()
    {
        var harness = await Harness.OpenedAsync();

        // Refreshed while off screen, so it reloads by itself once it is reached.
        await harness.ReportRangeAsync(DiscoverSection.Top);
        await harness.Model.RefreshCommand.ExecuteAsync(null);
        var gate = harness.HoldNext(DiscoverSection.Airing);
        var reload = harness.ReportRangeAsync(DiscoverSection.Airing);
        await gate.Requested;
        harness.Requests.Clear();

        await harness.Model.LoadMoreSectionCommand.ExecuteAsync(nameof(DiscoverSection.Airing));

        Assert.That(harness.Requests, Is.Empty);
        gate.Release();
        await reload;
    }

    [Test]
    public async Task LoadMore_AsksForTheSamePageSizeAsTheFirstPage()
    {
        // Two sizes would skip or repeat titles between page 1 and page 2, and 25 is the size the CI
        // fixtures are recorded at.
        var harness = await Harness.OpenedAsync();

        await harness.Model.LoadMoreSectionCommand.ExecuteAsync(nameof(DiscoverSection.Airing));

        Assert.That(harness.PageSizes, Is.All.EqualTo(25));
        Assert.That(harness.Pages[^1], Is.EqualTo(2));
    }

    private sealed class Gate<T>(Func<T> result)
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _requested = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Bounded, so a request that never comes fails the test instead of hanging the run.</summary>
        public Task Requested => _requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Release() => _release.TrySetResult();

        public async Task<T> WaitAsync()
        {
            _requested.TrySetResult();
            await _release.Task;
            return result();
        }
    }

    private sealed class Harness
    {
        private readonly IAniListClient _client = Substitute.For<IAniListClient>();
        private readonly Dictionary<DiscoverSection, Gate<(IReadOnlyList<BrowseMediaItem>, PageInfo?)>> _holds = [];
        private Exception? _failure;
        private Gate<string?>? _pendingAuthGate;

        public Harness()
        {
            _client
                .BrowseAnimePageAsync(
                    Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>(),
                    Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var section = SectionOf(call.ArgAt<string>(0), call.ArgAt<string?>(1), call.ArgAt<bool?>(4), call.ArgAt<string?>(5));
                    var page = call.ArgAt<int>(6);
                    Requests.Add(section);
                    AdultFilters.Add(call.ArgAt<bool?>(4));
                    Pages.Add(page);
                    PageSizes.Add(call.ArgAt<int>(7));

                    if (_failure is not null)
                    {
                        return Task.FromException<(IReadOnlyList<BrowseMediaItem>, PageInfo?)>(_failure);
                    }

                    return _holds.Remove(section, out var gate)
                        ? gate.WaitAsync()
                        : Task.FromResult(PageOf(section, page, ((int)section * 100) + page));
                });

            var auth = Substitute.For<IAuthService>();
            auth.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                var gate = Interlocked.Exchange(ref _pendingAuthGate, null);
                return gate is null ? Task.FromResult<string?>(Token) : gate.WaitAsync();
            });

            var dialogs = new ScriptedDialogService();
            Model = new DiscoverPageModel(
                _client,
                auth,
                Substitute.For<INavigationService>(),
                Feedback,
                dialogs,
                new ListEntryStatusFlow(dialogs), Substitute.For<IUpNextOffer>(),
                new ErrorReportService(NullLogger<ErrorReportService>.Instance),
                Clock,
                NullLogger<DiscoverPageModel>.Instance);
        }

        public DiscoverPageModel Model { get; }

        public ManualTimeProvider Clock { get; } = new(DateTimeOffset.UnixEpoch);

        public RecordingUserFeedback Feedback { get; } = new();

        public string? Token { get; set; } = "token";

        /// <summary>Every BrowseAnime request, by the row it was for.</summary>
        public List<DiscoverSection> Requests { get; } = [];

        public List<bool?> AdultFilters { get; } = [];

        public List<int> Pages { get; } = [];

        public List<int> PageSizes { get; } = [];

        /// <summary>Rows AniList has nothing for.</summary>
        public HashSet<DiscoverSection> Empty { get; } = [];

        /// <summary>A page with its first three rows loaded and on screen, as on a phone.</summary>
        public static async Task<Harness> OpenedAsync()
        {
            var harness = new Harness();
            await harness.Model.LoadAsync();
            await harness.ReportRangeAsync(DiscoverSection.Airing, DiscoverSection.Trending, DiscoverSection.Top);
            return harness;
        }

        public DiscoverRow Row(DiscoverSection section) => Model.Rows.Single(r => r.Definition.Section == section);

        public Task ReportRangeAsync(params DiscoverSection[] sections)
            => Model.SetRowsInRangeAsync([.. sections.Select(Row)]);

        public void Fail(Exception? exception) => _failure = exception;

        public Gate<(IReadOnlyList<BrowseMediaItem>, PageInfo?)> HoldNext(DiscoverSection section, int itemId = 1)
            => _holds[section] = new(() => PageOf(section, 1, itemId));

        public Gate<string?> GateNextAuthRead() => _pendingAuthGate = new(() => Token);

        private (IReadOnlyList<BrowseMediaItem>, PageInfo?) PageOf(DiscoverSection section, int page, int itemId)
            => (Empty.Contains(section) ? [] : [new BrowseMediaItem { Node = new RelatedMedia { Id = itemId } }],
                new PageInfo { HasNextPage = true, CurrentPage = page });

        private static DiscoverSection SectionOf(string sort, string? status, bool? isAdult, string? format)
            => DiscoverSectionDefinitions.All.Single(d =>
                d.Sort == sort && d.Status == status && d.Format == format
                && (d.AdultFilter is true) == (isAdult is true)).Section;
    }
}

/// <summary>Which rows are near enough to the screen to spend a request on (#236).</summary>
public class DiscoverRowRangeTests
{
    private const double RowHeight = 322;
    private const double Pitch = 342;

    [Test]
    public void AtTheTopOfAPhone_TheThreeVisibleRowsAreInRange()
        => Assert.That(InRange(scrollY: 0, viewport: 781), Is.EqualTo([0, 1, 2]));

    [Test]
    public void ASmallPhone_GetsFewerRows_AndATabletMore()
    {
        Assert.That(InRange(scrollY: 0, viewport: 420), Is.EqualTo([0, 1]));
        Assert.That(InRange(scrollY: 0, viewport: 1060), Is.EqualTo([0, 1, 2, 3]));
    }

    [Test]
    public void ARowComesIntoRange_AtTheLookAhead()
    {
        // Row 1 starts at 342.
        Assert.That(InRange(scrollY: 0, viewport: Pitch - DiscoverRowRange.LookAhead), Is.EqualTo([0]));
        Assert.That(InRange(scrollY: 0, viewport: Pitch - DiscoverRowRange.LookAhead + 1), Is.EqualTo([0, 1]));
    }

    [Test]
    public void RowsScrolledOffTheTop_AreOutOfRange()
        => Assert.That(InRange(scrollY: RowHeight, viewport: 300), Is.EqualTo([1, 2]));

    [Test]
    public void RowsWithNoHeightYet_AndAnUnmeasuredPage_AreNotInRange()
    {
        var row = new DiscoverRow(DiscoverSectionDefinitions.All[0], NoFetch);

        Assert.That(DiscoverRowRange.InRange([(row, 0, 0)], 0, 781), Is.Empty);
        Assert.That(DiscoverRowRange.InRange([(row, 0, RowHeight)], 0, 0), Is.Empty);
    }

    private static Task<(IReadOnlyList<BrowseMediaItem> Items, PageInfo? PageInfo)> NoFetch(
        int page, string sort, CancellationToken cancellationToken) => throw new NotSupportedException();

    private static List<int> InRange(double scrollY, double viewport)
    {
        var rows = DiscoverSectionDefinitions.All.Select(d => new DiscoverRow(d, NoFetch)).ToList();
        return DiscoverRowRange
            .InRange(rows.Select((row, i) => (row, i * Pitch, RowHeight)), scrollY, viewport)
            .Select(row => rows.IndexOf(row))
            .ToList();
    }
}
