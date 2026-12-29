using System.Net;
using System.Net.Http.Headers;
using AniSprinkles.Services.Abstractions;
using AniSprinkles.UnitTests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace AniSprinkles.UnitTests;

/// <summary>
/// Discover's row loading (#236) under orderings nobody wrote down: scrolls, refreshes, revisits,
/// 18+ and sign-in changes, retries and failures in any order, with responses landing at any point
/// between them. <see cref="DiscoverPageModelTests"/> covers the named cases.
/// </summary>
[NonParallelizable]
public class DiscoverRowLoadingStressTests
{
    public DiscoverRowLoadingStressTests()
    {
        TestDataBuilder.ResetAppSettings();
        AppSettings.DisplayAdultContent = false;
    }

    /// <summary>The seed is in every failure message, so a failing run can be repeated alone.</summary>
    [Test]
    public void AnyOrderOfEvents_KeepsOnePolicy_OneRequestAtATime_AndSettles()
    {
        for (var seed = 0; seed < 500; seed++)
        {
            TestDataBuilder.ResetAppSettings();
            AppSettings.DisplayAdultContent = seed % 2 == 0;
            using var session = new Session(seed);
            session.Run(steps: 80);
        }
    }

    [Test]
    public void TurningAdultContentOff_WhileRowsAreStillLoading_IsAppliedOnReturn()
    {
        AppSettings.DisplayAdultContent = true;
        using var session = new Session(seed: 0);
        var opening = session.Model.LoadAsync();

        // Off to Settings and back before the first row has arrived.
        AppSettings.DisplayAdultContent = false;
        var returning = session.Model.LoadAsync();
        session.SucceedAll();

        Assert.That(opening.IsCompletedSuccessfully && returning.IsCompletedSuccessfully, Is.True);
        Assert.That(session.Model.Rows.Where(r => r.Definition.AdultFilter is true && r.IsShown), Is.Empty);
        Assert.That(session.LoadedUnderAdultPolicy, Is.All.False);
        Assert.That(session.LoadedUnderAdultPolicy, Is.Not.Empty);
    }

    /// <summary>
    /// Discover over the real client and rate-limit handler (#235): once AniList says stop, neither
    /// scrolling nor an early Retry reaches the network, and Retry works again after the wait.
    /// </summary>
    [Test]
    public async Task DuringARateLimit_NothingReachesTheNetwork_UntilItEnds()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var limited = false;
        var network = new ScriptedGraphQlHandler(_ =>
        {
            if (!limited)
            {
                return ScriptedGraphQlHandler.Data(
                    """{"Page":{"pageInfo":{"currentPage":1,"hasNextPage":true},"media":[{"id":5,"type":"ANIME"}]}}""");
            }

            var refusal = ScriptedGraphQlHandler.GraphQlError("Too Many Requests.", HttpStatusCode.TooManyRequests);
            refusal.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(40));
            return refusal;
        });
        using var http = new HttpClient(
            new AniListRateLimitHandler(clock, NullLogger<AniListRateLimitHandler>.Instance) { InnerHandler = network });
        var auth = Substitute.For<IAuthService>();
        auth.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns((string?)null);
        var client = new AniListClient(
            http, auth, Substitute.For<IOutageStateService>(), NullLogger<AniListClient>.Instance);
        var model = CreateModel(client, auth, clock);

        await model.LoadAsync();
        Assert.That(network.CallCount, Is.EqualTo(1));

        limited = true;
        await model.SetRowsInRangeAsync([model.Rows[0], model.Rows[1], model.Rows[2]]);
        Assert.That(network.CallCount, Is.EqualTo(2));
        Assert.That(model.Rows[1].NeedsRetry && model.Rows[2].NeedsRetry, Is.True);

        // AniList would answer now, but the hold has not run out.
        limited = false;
        await model.SetRowsInRangeAsync([model.Rows[3], model.Rows[4]]);
        await model.RetryRowCommand.ExecuteAsync(model.Rows[1].SectionKey);
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.That(network.CallCount, Is.EqualTo(2));
        Assert.That(model.Rows[0].HasItems, Is.True);
        Assert.That(model.IsBusy, Is.False);

        clock.Advance(TimeSpan.FromSeconds(41));
        await model.RetryRowCommand.ExecuteAsync(model.Rows[1].SectionKey);
        Assert.That(network.CallCount, Is.EqualTo(3));
        Assert.That(model.Rows[1].HasItems, Is.True);
    }

    private static DiscoverPageModel CreateModel(IAniListClient client, IAuthService auth, TimeProvider clock)
    {
        var dialogs = new ScriptedDialogService();
        return new DiscoverPageModel(
            client, auth, Substitute.For<INavigationService>(), new RecordingUserFeedback(), dialogs,
            new ListEntryStatusFlow(dialogs), Substitute.For<IUpNextOffer>(),
            new ErrorReportService(NullLogger<ErrorReportService>.Instance), clock,
            NullLogger<DiscoverPageModel>.Instance);
    }

    /// <summary>
    /// Runs every continuation on the test's own thread, in the order posted, as Android's UI thread
    /// does. Without it some land on pool threads, and a seed no longer replays the same run.
    /// </summary>
    private sealed class UiThread : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _posted = [];

        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue((d, state));

        public void RunAll()
        {
            while (_posted.TryDequeue(out var work))
            {
                work.Callback(work.State);
            }
        }
    }

    private sealed class Session : IDisposable
    {
        private readonly SynchronizationContext? _original = SynchronizationContext.Current;
        private readonly UiThread _ui = new();
        private static readonly ApiErrorKind[] Failures =
            [ApiErrorKind.Network, ApiErrorKind.RateLimited, ApiErrorKind.ServiceOutage, ApiErrorKind.Unknown];

        private readonly int _seed;
        private readonly Random _random;
        private readonly ManualTimeProvider _clock = new(DateTimeOffset.UnixEpoch);
        private readonly List<PendingRequest> _pending = [];
        private readonly List<TaskCompletionSource<string?>> _pendingAuth = [];
        private readonly List<Task> _work = [];
        private bool _signedIn = true;
        private bool _holdAuth;
        private int _nextId;

        /// <summary>The 18+ setting as of the last time the page model read who is signed in, which is
        /// when it decides what to load under.</summary>
        private bool _policy;

        public Session(int seed)
        {
            SynchronizationContext.SetSynchronizationContext(_ui);
            _seed = seed;
            _random = new Random(seed);

            var client = Substitute.For<IAniListClient>();
            client
                .BrowseAnimePageAsync(
                    Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int?>(),
                    Arg.Any<bool?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(),
                    Arg.Any<CancellationToken>())
                .Returns(call => Request(call.ArgAt<bool?>(4), call.ArgAt<int>(6), call.ArgAt<CancellationToken>(8)));

            var auth = Substitute.For<IAuthService>();
            auth.GetAccessTokenAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                if (_holdAuth)
                {
                    var held = new TaskCompletionSource<string?>();
                    _pendingAuth.Add(held);
                    return held.Task;
                }

                _policy = AppSettings.DisplayAdultContent;
                return Task.FromResult(_signedIn ? "token" : null);
            });

            Model = CreateModel(client, auth, _clock);
        }

        public DiscoverPageModel Model { get; }

        /// <summary>For every card on the page, whether 18+ was on when it was requested.</summary>
        public IEnumerable<bool> LoadedUnderAdultPolicy
            => Model.Rows.SelectMany(r => r.Items).Select(i => i.Node?.Id % 2 == 1);

        public void Dispose() => SynchronizationContext.SetSynchronizationContext(_original);

        public void Run(int steps)
        {
            for (var step = 0; step < steps; step++)
            {
                Step();

                // Sometimes the next event is handled before the last one's follow-up work.
                if (_random.Next(4) > 0)
                {
                    _ui.RunAll();
                }

                CheckInvariants($"seed {_seed}, step {step}");
            }

            // Everything answers, then the user comes back to the page once more.
            _holdAuth = false;
            SucceedAll();
            _work.Add(Model.LoadAsync());
            SucceedAll();

            var where = $"seed {_seed}, settled";
            CheckAllFinished(where);
            CheckInvariants(where);
            Assert.That(Model.IsBusy, Is.False, where);
            Assert.That(Model.CurrentState, Is.EqualTo(PageState.Content), where);
            Assert.That(LoadedUnderAdultPolicy, Is.All.EqualTo(AppSettings.DisplayAdultContent), where);

            // Whatever is scrolled to now loads or offers Retry; no spinner is left with nothing behind it.
            foreach (var row in Model.Rows.Where(r => r.IsShown))
            {
                _work.Add(Model.SetRowsInRangeAsync([row]));
                SucceedAll();
                Assert.That(row.IsPlaceholder, Is.False, $"{where}, {row.SectionKey}");
            }

            CheckAllFinished(where);
        }

        public void SucceedAll()
        {
            _ui.RunAll();
            while (_pendingAuth.Count > 0 || _pending.Count > 0)
            {
                if (_pendingAuth.Count > 0)
                {
                    ReleaseAuth();
                }
                else
                {
                    Take().Succeed();
                }

                _ui.RunAll();
            }
        }

        private void CheckAllFinished(string where)
            => Assert.That(_work.Where(t => !t.IsCompletedSuccessfully), Is.Empty, $"{where}: a command never finished");

        private void Step()
        {
            switch (_random.Next(16))
            {
                case <= 2:
                    var first = _random.Next(Model.Rows.Count);
                    _work.Add(Model.SetRowsInRangeAsync([.. Model.Rows.Skip(first).Take(_random.Next(1, 5)).Where(r => r.IsShown)]));
                    break;
                case <= 6:
                    if (_pending.Count > 0)
                    {
                        Take().Succeed();
                    }

                    break;
                case 7:
                    if (_pending.Count > 0)
                    {
                        Take().Fail(new AniListApiException(Failures[_random.Next(Failures.Length)], "scripted"));
                    }

                    break;
                case 8:
                    _work.Add(Model.RefreshCommand.ExecuteAsync(null));
                    break;
                case 9:
                    _work.Add(Model.LoadAsync());
                    break;
                case 10:
                    AppSettings.DisplayAdultContent = !AppSettings.DisplayAdultContent;
                    break;
                case 11:
                    _signedIn = !_signedIn;
                    break;
                case 12:
                    _clock.Advance(TimeSpan.FromMinutes(_random.Next(1, 25)));
                    break;
                case 13:
                    _work.Add(Model.RetryRowCommand.ExecuteAsync(AnyRow().SectionKey));
                    break;
                case 14:
                    _work.Add(Model.LoadMoreSectionCommand.ExecuteAsync(AnyRow().SectionKey));
                    break;
                default:
                    _holdAuth = !_holdAuth;
                    if (_pendingAuth.Count > 0)
                    {
                        ReleaseAuth();
                    }

                    break;
            }
        }

        private void CheckInvariants(string where)
        {
            Assert.That(
                _pending.Count(r => r.Page == 1 && !r.Cancelled), Is.LessThanOrEqualTo(1),
                $"{where}: more than one row loading at once");
            Assert.That(
                LoadedUnderAdultPolicy, Is.All.EqualTo(_policy), $"{where}: cards from another 18+ setting");
            Assert.That(
                Model.Rows.Where(r => r.Definition.AdultFilter is true && r.IsShown && !_policy), Is.Empty,
                $"{where}: an 18+ row is showing");
            Assert.That(
                _work.Where(t => t.IsFaulted), Is.Empty, $"{where}: a command threw");
        }

        private DiscoverRow AnyRow() => Model.Rows[_random.Next(Model.Rows.Count)];

        private PendingRequest Take()
        {
            var request = _pending[_random.Next(_pending.Count)];
            _pending.Remove(request);
            return request;
        }

        private void ReleaseAuth()
        {
            var held = _pendingAuth[0];
            _pendingAuth.RemoveAt(0);
            _policy = AppSettings.DisplayAdultContent;
            held.SetResult(_signedIn ? "token" : null);
        }

        private Task<(IReadOnlyList<BrowseMediaItem>, PageInfo?)> Request(bool? isAdult, int page, CancellationToken cancellationToken)
        {
            // False is what "18+ off" sends for an ordinary row; true or no filter needs it on.
            Assert.That(isAdult is false, Is.EqualTo(!_policy), $"seed {_seed}: a request under the wrong 18+ setting");

            // Odd ids mark cards fetched while 18+ was on.
            var id = (++_nextId * 2) + (isAdult is false ? 0 : 1);
            var request = new PendingRequest(id, page, cancellationToken);
            _pending.Add(request);
            return request.Task;
        }
    }

    /// <summary>A request on its way. It can still answer after being cancelled, as a real one can.</summary>
    private sealed class PendingRequest(int id, int page, CancellationToken cancellationToken)
    {
        private readonly TaskCompletionSource<(IReadOnlyList<BrowseMediaItem>, PageInfo?)> _response = new();

        public int Page => page;

        public bool Cancelled => cancellationToken.IsCancellationRequested;

        public Task<(IReadOnlyList<BrowseMediaItem>, PageInfo?)> Task => _response.Task;

        public void Succeed()
        {
            // Half the cancelled ones notice; the rest arrive late.
            if (Cancelled && id % 4 < 2)
            {
                _response.SetCanceled(cancellationToken);
                return;
            }

            _response.SetResult((
                [new BrowseMediaItem { Node = new RelatedMedia { Id = id } }],
                new PageInfo { HasNextPage = true, CurrentPage = page }));
        }

        public void Fail(Exception exception) => _response.SetException(exception);
    }
}
