using System.Net;
using System.Net.Http.Headers;
using AniSprinkles.UnitTests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace AniSprinkles.UnitTests;

public class AniListRateLimitHandlerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK);

    private static HttpResponseMessage TooMany(int retryAfterSeconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
        return response;
    }

    private static HttpRequestMessage Request() =>
        new(HttpMethod.Post, "https://graphql.anilist.co") { Content = new StringContent("{\"query\":\"x\"}") };

    private static AniListRateLimitHandler CreateHandler(
        HttpMessageHandler inner,
        ManualTimeProvider time,
        int maxRetries = 3,
        TimeSpan? maxAutoRetryWait = null,
        TimeSpan? minSpacing = null)
        => new(
            time,
            NullLogger<AniListRateLimitHandler>.Instance,
            maxRetries: maxRetries,
            maxAutoRetryWait: maxAutoRetryWait ?? TimeSpan.FromSeconds(5),
            minSpacing: minSpacing)
        {
            InnerHandler = inner,
        };

    [Test]
    public async Task SendAsync_CarriesRequestOptionsThroughTheRetryTemplate()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));

        using var callerCts = new CancellationTokenSource();
        var request = Request();
        request.Options.Set(LoggingHandler.CallerCancellationToken, callerCts.Token);

        await invoker.SendAsync(request, TestContext.CurrentContext.CancellationToken);

        // Every send goes out as a rebuilt RequestTemplate, not the caller's message — that is what
        // lets a 429 be retried, since a request and its content stream can only be sent once. So
        // anything recorded on Options has to be copied across, or it silently never reaches the
        // handlers below. LoggingHandler's caller-token lookup is the first thing that depends on it.
        var sent = inner.LastRequest;
        Assert.That(sent, Is.Not.Null);
        Assert.That(sent.Options.TryGetValue(LoggingHandler.CallerCancellationToken, out var carried), Is.True);
        Assert.That(carried, Is.EqualTo(callerCts.Token));
    }

    [Test]
    public async Task SendAsync_CarriesRequestHeadersThroughTheRetryTemplate()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));

        var request = Request();
        request.Headers.Referrer = new Uri("https://anilist.co/");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token-abc");

        await invoker.SendAsync(request, TestContext.CurrentContext.CancellationToken);

        // Same rebuild hazard as the Options test above, but the cost of losing these is remote
        // rather than local: AniList answers a request carrying neither header with a 403 whose body
        // claims the API is down (#160). A template that dropped them would turn every retry into a
        // fake outage, and the retry path is exactly where nobody looks.
        var sent = inner.LastRequest;
        Assert.That(sent, Is.Not.Null);
        Assert.That(sent.Headers.Referrer?.ToString(), Is.EqualTo("https://anilist.co/"));
        Assert.That(sent.Headers.Authorization?.Parameter, Is.EqualTo("token-abc"));
    }

    [Test]
    public async Task SendAsync_SuccessfulResponse_PassesThroughUnchanged()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));

        var response = await invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(inner.CallCount, Is.EqualTo(1));
    }

    [Test]
    public async Task SendAsync_TooManyRequestsThenSuccess_WaitsRetryAfterThenRetries()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(1) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));

        var task = invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);
        await time.AdvanceUntilCompleteAsync(task, TimeSpan.FromSeconds(1));
        var response = await task;

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(inner.CallCount, Is.EqualTo(2));
    }

    [Test]
    public async Task SendAsync_RetryAfterExceedsCap_SurfacesRateLimitedImmediately()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => TooMany(30)); // > 5s cap
        using var invoker = new HttpMessageInvoker(
            CreateHandler(inner, time, maxAutoRetryWait: TimeSpan.FromSeconds(5)));

        var ex = await Assert.ThrowsAsync<AniListApiException>(() => invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken));

        Assert.That(ex.Kind, Is.EqualTo(ApiErrorKind.RateLimited));
        Assert.That(inner.CallCount, Is.EqualTo(1)); // no retry attempted
    }

    [Test]
    public async Task SendAsync_PersistentTooManyRequests_ThrowsRateLimitedAfterMaxRetries()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => TooMany(1));
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time, maxRetries: 2));

        var task = invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);
        await time.AdvanceUntilCompleteAsync(task, TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<AniListApiException>(() => task);
        Assert.That(ex.Kind, Is.EqualTo(ApiErrorKind.RateLimited));
        Assert.That(inner.CallCount, Is.EqualTo(3)); // initial + 2 retries
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task SendAsync_InnerHandlerSlowerThanTheTestLoop_StillRetriesToCompletion()
    {
        // The CI hang (#178): on a loaded runner the handler reached its retry delay only after
        // the test had finished advancing the fake clock, so the delay's timer was never fired.
        // A response that takes real time to arrive reproduces that ordering on any machine.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(async i =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            return i < 2 ? TooMany(1) : Ok();
        });
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time, maxRetries: 2));

        var task = invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);
        await time.AdvanceUntilCompleteAsync(task, TimeSpan.FromSeconds(1));
        var response = await task;

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(inner.CallCount, Is.EqualTo(3));
    }

    [Test]
    public async Task SendAsync_ConcurrentRequests_AreSerialized()
    {
        var time = new ManualTimeProvider(Start);
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? gate.Task : Task.FromResult(Ok()));
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));

        var first = invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);
        var second = invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);

        // Let the second request progress as far as it can — it must block on the gate's semaphore,
        // so the inner handler is only ever entered once while the first is held open.
        for (var i = 0; i < 20; i++)
        {
            await Task.Yield();
        }

        Assert.That(inner.CallCount, Is.EqualTo(1));

        gate.SetResult(Ok());
        await Task.WhenAll(first, second);

        Assert.That(inner.CallCount, Is.EqualTo(2));
    }

    [Test]
    public async Task SendAsync_CancelledDuringRetryDelay_ThrowsOperationCanceled()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => TooMany(2));
        using var cts = new CancellationTokenSource();
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));

        var task = invoker.SendAsync(Request(), cts.Token);
        // First attempt has happened (429); handler is now waiting out Retry-After.
        await Task.Yield();
        cts.Cancel();

        await Assert.CatchAsync<OperationCanceledException>(() => task);
        Assert.That(inner.CallCount, Is.EqualTo(1));
    }

    // ── After a 429 (#235) ─────────────────────────────────────────

    private static readonly TimeSpan RealTimeLimit = TimeSpan.FromSeconds(5);

    /// <summary>A 429 as AniList sends it, with <c>X-RateLimit-Reset</c> beside <c>Retry-After</c>.</summary>
    private static HttpResponseMessage TooManyWithReset(int retryAfterSeconds, DateTimeOffset resetAt)
    {
        var response = TooMany(retryAfterSeconds);
        response.Headers.Add("X-RateLimit-Limit", "30");
        response.Headers.Add("X-RateLimit-Remaining", "0");
        response.Headers.Add("X-RateLimit-Reset", resetAt.ToUnixTimeSeconds().ToString());
        return response;
    }

    private static async Task AssertRateLimitedAsync(Func<Task<HttpResponseMessage>> send)
    {
        // The fake clock is never advanced here, so a request that waits instead of failing trips
        // the real-time limit and fails the test as a TimeoutException.
        var ex = await Assert.ThrowsAsync<AniListApiException>(() => send().WaitAsync(RealTimeLimit));
        Assert.That(ex.Kind, Is.EqualTo(ApiErrorKind.RateLimited));
    }

    [Test]
    public async Task SendAsync_AfterALongTooManyRequests_FailsFastWithoutTouchingTheNetwork()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => TooManyWithReset(37, Start.AddSeconds(37)));
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));

        Assert.That(inner.CallCount, Is.EqualTo(1));
    }

    [Test]
    public async Task SendAsync_AlreadyQueuedWhenTheTooManyRequestsArrives_FailsFastToo()
    {
        var time = new ManualTimeProvider(Start);
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new QueuedHttpMessageHandler(_ => gate.Task);
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        var first = invoker.SendAsync(Request(), ct);
        var queued = invoker.SendAsync(Request(), ct);
        gate.SetResult(TooManyWithReset(37, Start.AddSeconds(37)));

        await AssertRateLimitedAsync(() => first);
        await AssertRateLimitedAsync(() => queued);
        Assert.That(inner.CallCount, Is.EqualTo(1));
    }

    [Test]
    public async Task SendAsync_WithinTheCapOfTheBlockEnding_WaitsItOut()
    {
        // Exactly the 5 s cap left: still a wait, not a failure.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(37) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        time.Advance(TimeSpan.FromSeconds(32));

        var pending = invoker.SendAsync(Request(), ct);
        await time.AdvanceUntilCompleteAsync(pending, TimeSpan.FromSeconds(1));

        Assert.That((await pending).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(time.GetUtcNow(), Is.EqualTo(Start.AddSeconds(37)));
    }

    [Test]
    public async Task SendAsync_AfterTheBlock_GoesOutNormally()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(37) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        time.Advance(TimeSpan.FromSeconds(37));

        var response = await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SendAsync_HugeRetryAfter_BlocksForAMinuteThenLetsOneRequestCheck()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => TooMany(600));
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        time.Advance(TimeSpan.FromSeconds(54));
        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        Assert.That(inner.CallCount, Is.EqualTo(1));

        time.Advance(TimeSpan.FromSeconds(6));
        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        Assert.That(inner.CallCount, Is.EqualTo(2));

        // The check was refused as well, so the next request is blocked again.
        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        Assert.That(inner.CallCount, Is.EqualTo(2));
    }

    [TestCase(10)]
    [TestCase(3600)]
    public async Task SendAsync_ClockMovedBackDuringABlock_StillEndsItOnTime(int secondsBack)
    {
        // Partway through, so a small step leaves a remainder shorter than the block itself and
        // cannot be told from a normal one by its length.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(37) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        time.Advance(TimeSpan.FromSeconds(30));
        time.SetClockBy(TimeSpan.FromSeconds(-secondsBack));

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct)); // 7 s left
        time.Advance(TimeSpan.FromSeconds(7));

        var response = await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SendAsync_ClockMovedBackThenCatchingUp_DoesNotBringTheBlockBack()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(37) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        time.SetClockBy(TimeSpan.FromHours(-1));
        time.Advance(TimeSpan.FromHours(1)); // the clock reads the moment the block began again

        var response = await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SendAsync_PhoneSleptThroughTheBlock_LetsTheNextRequestThrough()
    {
        // The monotonic clock can stop while the phone sleeps, so on its own it would still be
        // counting a block that ended minutes ago.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(37) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        time.SetClockBy(TimeSpan.FromMinutes(10));

        var response = await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SendAsync_ClockSetBackAfterTheBlockEnded_DoesNotBringItBack()
    {
        // The wall clock alone ended the block, so setting it back would leave only the monotonic
        // clock, which has barely moved.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(37) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        time.SetClockBy(TimeSpan.FromMinutes(10));
        await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        time.Advance(TimeSpan.FromSeconds(1));
        time.SetClockBy(TimeSpan.FromMinutes(-10));

        var response = await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SendAsync_ClockSetBackAfterTheSpacingEnded_DoesNotBringItBack()
    {
        // The second send fails, so it does not start a new gap of its own to replace the old one.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 1 ? throw new HttpRequestException("offline") : Ok());
        using var invoker = new HttpMessageInvoker(
            CreateHandler(inner, time, minSpacing: TimeSpan.FromSeconds(8)));
        var ct = TestContext.CurrentContext.CancellationToken;

        await invoker.SendAsync(Request(), ct);
        time.SetClockBy(TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct));
        time.SetClockBy(TimeSpan.FromMinutes(-10));

        var response = await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SendAsync_ShortRetryAfter_IgnoresAFarAwayReset()
    {
        // The reset is an absolute time compared against the phone's clock, so a skewed clock can
        // put it anywhere. Retry-After counts from now and is the one to believe.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooManyWithReset(1, Start.AddMinutes(10)) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));

        var pending = invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);
        await time.AdvanceUntilCompleteAsync(pending, TimeSpan.FromSeconds(1));

        Assert.That((await pending).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(time.GetUtcNow(), Is.EqualTo(Start.AddSeconds(1)));
    }

    [Test]
    public async Task SendAsync_SuccessWithNothingRemaining_DoesNotDelayTheNextRequest()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ =>
        {
            var response = Ok();
            response.Headers.Add("X-RateLimit-Limit", "30");
            response.Headers.Add("X-RateLimit-Remaining", "0");
            return response;
        });
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await invoker.SendAsync(Request(), ct);
        await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);

        Assert.That(inner.CallCount, Is.EqualTo(2));
    }

    [Test]
    public async Task SendAsync_MinSpacing_IsWaitedOutEvenOverTheCap()
    {
        // The tools' own throttle is not a rate-limit block, so the cap has no say in it.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => Ok());
        using var invoker = new HttpMessageInvoker(
            CreateHandler(inner, time, minSpacing: TimeSpan.FromSeconds(8)));
        var ct = TestContext.CurrentContext.CancellationToken;

        await invoker.SendAsync(Request(), ct);
        var pending = invoker.SendAsync(Request(), ct);
        await time.AdvanceUntilCompleteAsync(pending, TimeSpan.FromSeconds(1));

        Assert.That(inner.CallCount, Is.EqualTo(2));
        Assert.That(time.GetUtcNow(), Is.EqualTo(Start.AddSeconds(8)));
    }

    [Test]
    public async Task SendAsync_LongWaitCap_WaitsOutAWholeWindow()
    {
        // How the recorder and the list cloner run: nobody is watching a spinner, and failing fast
        // would fail every entry left.
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(37) : Ok());
        using var invoker = new HttpMessageInvoker(
            CreateHandler(inner, time, maxAutoRetryWait: TimeSpan.FromSeconds(90)));

        var pending = invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);
        await time.AdvanceUntilCompleteAsync(pending, TimeSpan.FromSeconds(1));

        Assert.That((await pending).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(inner.CallCount, Is.EqualTo(2));
    }

    [Test]
    public async Task SendAsync_AfterRetriesAreExhausted_TheNextRequestWaitsOutTheShortBlock()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i < 2 ? TooMany(2) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time, maxRetries: 1));
        var ct = TestContext.CurrentContext.CancellationToken;

        var first = invoker.SendAsync(Request(), ct);
        await time.AdvanceUntilCompleteAsync(first, TimeSpan.FromSeconds(1));
        await AssertRateLimitedAsync(() => first);
        Assert.That(time.GetUtcNow(), Is.EqualTo(Start.AddSeconds(2)));

        var second = invoker.SendAsync(Request(), ct);
        await time.AdvanceUntilCompleteAsync(second, TimeSpan.FromSeconds(1));

        Assert.That((await second).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(time.GetUtcNow(), Is.EqualTo(Start.AddSeconds(4)));
    }

    [Test]
    public async Task SendAsync_RetryAfterAsADate_BlocksUntilThen()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i =>
        {
            var response = i == 0 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Ok();
            if (i == 0)
            {
                response.Headers.RetryAfter = new RetryConditionHeaderValue(Start.AddSeconds(20));
            }

            return response;
        });
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        Assert.That(inner.CallCount, Is.EqualTo(1));

        time.Advance(TimeSpan.FromSeconds(20));
        var response = await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SendAsync_NoRetryAfter_BacksOffAndRetries()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i =>
            i < 2 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));

        var pending = invoker.SendAsync(Request(), TestContext.CurrentContext.CancellationToken);
        await time.AdvanceUntilCompleteAsync(pending, TimeSpan.FromSeconds(1));

        Assert.That((await pending).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(time.GetUtcNow(), Is.EqualTo(Start.AddSeconds(3))); // 1 s + 2 s
    }

    [Test]
    public async Task SendAsync_CancelledWhileWaitingOutTheBlock_ReleasesTheGate()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(i => i == 0 ? TooMany(37) : Ok());
        using var invoker = new HttpMessageInvoker(CreateHandler(inner, time));
        var ct = TestContext.CurrentContext.CancellationToken;
        using var cts = new CancellationTokenSource();

        await AssertRateLimitedAsync(() => invoker.SendAsync(Request(), ct));
        time.Advance(TimeSpan.FromSeconds(34));
        var cancelled = invoker.SendAsync(Request(), cts.Token);
        cts.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => cancelled.WaitAsync(RealTimeLimit, ct));
        Assert.That(inner.CallCount, Is.EqualTo(1));

        time.Advance(TimeSpan.FromSeconds(3));
        var response = await invoker.SendAsync(Request(), ct).WaitAsync(RealTimeLimit, ct);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task SendAsync_ClockMovedBack_DoesNotExtendTheMinSpacing()
    {
        var time = new ManualTimeProvider(Start);
        var inner = new QueuedHttpMessageHandler(_ => Ok());
        using var invoker = new HttpMessageInvoker(
            CreateHandler(inner, time, minSpacing: TimeSpan.FromSeconds(8)));
        var ct = TestContext.CurrentContext.CancellationToken;

        await invoker.SendAsync(Request(), ct);
        time.SetClockBy(TimeSpan.FromHours(-1));
        var pending = invoker.SendAsync(Request(), ct);
        await time.AdvanceUntilCompleteAsync(pending, TimeSpan.FromSeconds(1));

        Assert.That(time.GetUtcNow(), Is.EqualTo(Start.AddHours(-1).AddSeconds(8)));
    }

}
