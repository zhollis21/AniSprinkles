using System.Net;
using Microsoft.Extensions.Logging;

namespace AniSprinkles.Services;

/// <summary>
/// A <see cref="DelegatingHandler"/> that makes the shared AniList <see cref="HttpClient"/>
/// rate-limit aware. AniList allows 90 units a minute nominally (currently degraded to 30), has a
/// burst limiter on top, and replies to overflow with HTTP 429 + a <c>Retry-After</c> header. This
/// handler:
/// <list type="bullet">
/// <item>Serializes all outgoing requests through a single <see cref="SemaphoreSlim"/> so we never
/// trip the burst limiter (sequential requests are naturally spaced by round-trip latency).</item>
/// <item>On 429, waits <c>Retry-After</c> and retries transparently — but only up to
/// <see cref="_maxRetries"/> times and only if the wait is at most <see cref="_maxAutoRetryWait"/>,
/// so the UI never hangs. Otherwise it surfaces <see cref="ApiErrorKind.RateLimited"/>.</item>
/// <item>Until that <c>Retry-After</c> has run out (<see cref="MaxBlock"/> at most), applies the same
/// cap to every later request: a short remainder is waited out, a longer one fails at once with
/// <see cref="ApiErrorKind.RateLimited"/> and never reaches the network.</item>
/// </list>
/// It does not try to slow down before the limit (#235). Measured signed out in November 2026, the
/// budget is a fixed 60 s window starting at its first request. A 429 adds no wait beyond the end of
/// that window, and retrying during it does not extend it. Only a 429 says when the window ends, so
/// pacing ahead of one would have to guess.
/// <para>
/// <c>X-RateLimit-Reset</c> is deliberately not read: it is an absolute time, so it is only as right
/// as the phone's clock. <c>Retry-After</c> counts from now and points at the same moment.
/// </para>
/// All time-based waits go through an injected <see cref="TimeProvider"/> so tests can drive
/// retry/backoff deterministically with a fake clock.
/// </summary>
public sealed class AniListRateLimitHandler : DelegatingHandler
{
    /// <summary>
    /// The longest a 429 can block later requests, matching AniList's 60 s window. It keeps a bad
    /// <c>Retry-After</c> from locking the app out until it restarts: past it, one request goes
    /// through to check.
    /// </summary>
    private static readonly TimeSpan MaxBlock = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _time;
    private readonly ILogger<AniListRateLimitHandler> _logger;
    private readonly int _maxRetries;
    private readonly TimeSpan _maxAutoRetryWait;
    private readonly TimeSpan _minSpacing;

    // Guarded by _gate (requests are serialized, so plain fields are safe).
    private Hold _spacing;
    private Hold _block;

    public AniListRateLimitHandler(
        TimeProvider timeProvider,
        ILogger<AniListRateLimitHandler> logger,
        int maxRetries = 3,
        TimeSpan? maxAutoRetryWait = null,
        TimeSpan? minSpacing = null)
    {
        _time = timeProvider;
        _logger = logger;
        _maxRetries = maxRetries;
        _maxAutoRetryWait = maxAutoRetryWait ?? TimeSpan.FromSeconds(5);
        _minSpacing = minSpacing ?? TimeSpan.Zero;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Buffer the request so it can be re-issued on retry (an HttpRequestMessage / its content
        // stream can only be sent once).
        var template = await RequestTemplate.CaptureAsync(request, cancellationToken).ConfigureAwait(false);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await WaitForSlotAsync(cancellationToken).ConfigureAwait(false);

                var response = await base.SendAsync(template.Build(), cancellationToken).ConfigureAwait(false);
                _spacing = StartHold(_minSpacing);

                if (response.StatusCode != HttpStatusCode.TooManyRequests)
                {
                    return response;
                }

                var retryAfter = GetRetryAfter(response, attempt);
                response.Dispose();
                _block = StartHold(retryAfter < MaxBlock ? retryAfter : MaxBlock);

                if (attempt >= _maxRetries || retryAfter > _maxAutoRetryWait)
                {
                    _logger.LogWarning(
                        "AniList 429 not auto-retried (attempt {Attempt}, retryAfter {RetryAfter}s)",
                        attempt, retryAfter.TotalSeconds);
                    throw RateLimited();
                }

                _logger.LogWarning(
                    "AniList 429 — retrying after {RetryAfter}s (attempt {Attempt})",
                    retryAfter.TotalSeconds, attempt + 1);
                await Task.Delay(retryAfter, _time, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WaitForSlotAsync(CancellationToken cancellationToken)
    {
        var blocked = Remaining(ref _block);
        var spacing = Remaining(ref _spacing);
        if (blocked > _maxAutoRetryWait)
        {
            _logger.LogWarning(
                "AniList request refused: still rate limited for {Remaining}s",
                blocked.TotalSeconds);
            throw RateLimited();
        }

        var wait = blocked > spacing ? blocked : spacing;
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
        }
    }

    private Hold StartHold(TimeSpan length) => new(length, _time.GetUtcNow(), _time.GetTimestamp());

    /// <summary>
    /// What is left of a hold, or zero once it is over. Each clock can lag: the wall clock when it is
    /// set back, the monotonic one while the phone sleeps. So the one that says more time has passed
    /// is believed. A hold that is over is cleared, or setting the wall clock back could revive it.
    /// </summary>
    private TimeSpan Remaining(ref Hold hold)
    {
        var byWallClock = _time.GetUtcNow() - hold.StartedAt;
        var byMonotonicClock = _time.GetElapsedTime(hold.StartedTimestamp);
        var remaining = hold.Length - (byWallClock > byMonotonicClock ? byWallClock : byMonotonicClock);
        if (remaining > TimeSpan.Zero)
        {
            return remaining;
        }

        hold = default;
        return TimeSpan.Zero;
    }

    /// <summary>A stretch of time during which requests are held back, and when it began on both clocks.</summary>
    private readonly record struct Hold(TimeSpan Length, DateTimeOffset StartedAt, long StartedTimestamp);

    private static AniListApiException RateLimited() => new(
        ApiErrorKind.RateLimited,
        "AniList rate limit reached. Please wait a moment and try again.");

    private TimeSpan GetRetryAfter(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
            {
                return delta;
            }

            if (retryAfter.Date is { } date)
            {
                var untilDate = date - _time.GetUtcNow();
                if (untilDate > TimeSpan.Zero)
                {
                    return untilDate;
                }
            }
        }

        // No usable header — exponential backoff (1s, 2s, 4s, ...).
        return TimeSpan.FromSeconds(Math.Pow(2, attempt));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _gate.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// A buffered snapshot of an <see cref="HttpRequestMessage"/> that can rebuild fresh,
    /// independently-sendable copies for each retry attempt.
    /// </summary>
    private sealed class RequestTemplate
    {
        private HttpMethod _method = HttpMethod.Get;
        private Uri? _requestUri;
        private Version _version = HttpVersion.Version11;
        private byte[]? _content;
        private List<KeyValuePair<string, IEnumerable<string>>> _requestHeaders = [];
        private List<KeyValuePair<string, IEnumerable<string>>> _contentHeaders = [];
        private List<KeyValuePair<string, object?>> _options = [];

        public static async Task<RequestTemplate> CaptureAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var template = new RequestTemplate
            {
                _method = request.Method,
                _requestUri = request.RequestUri,
                _version = request.Version,
                _requestHeaders = request.Headers.ToList(),
                // Every send below goes out as a rebuilt message, including the first one, so an
                // Option the caller recorded reaches the inner handlers only if it is copied here.
                // LoggingHandler.CallerCancellationToken is the first thing that depends on it.
                _options = ((IDictionary<string, object?>)request.Options).ToList(),
            };

            if (request.Content is not null)
            {
                template._content = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                template._contentHeaders = request.Content.Headers.ToList();
            }

            return template;
        }

        public HttpRequestMessage Build()
        {
            var request = new HttpRequestMessage(_method, _requestUri) { Version = _version };

            foreach (var header in _requestHeaders)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            foreach (var option in _options)
            {
                ((IDictionary<string, object?>)request.Options)[option.Key] = option.Value;
            }

            if (_content is not null)
            {
                request.Content = new ByteArrayContent(_content);
                request.Content.Headers.Clear();
                foreach (var header in _contentHeaders)
                {
                    request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            return request;
        }
    }
}
