using System.Diagnostics;

namespace DownloadManager.Engine;

/// <summary>
/// Token bucket with debt accounting. <see cref="Reserve"/> never blocks; it returns how long the caller must wait,
/// so several workers sharing one limiter queue up fairly and the aggregate rate converges on the limit.
/// Raising the limit or removing it wakes sleeping workers immediately.
/// </summary>
public sealed class TokenBucketSpeedLimiter
{
    private static readonly TimeSpan MaxSingleDelay = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private long _rate;
    private double _tokens;
    private long _last = Stopwatch.GetTimestamp();
    private CancellationTokenSource _rateSignal = new();

    public TokenBucketSpeedLimiter(long bytesPerSecond = 0) => _rate = Math.Max(0, bytesPerSecond);

    /// <summary>0 = unlimited. Can be changed while downloads are running.</summary>
    public long BytesPerSecond
    {
        get { lock (_gate) return _rate; }
        set
        {
            CancellationTokenSource? toCancel = null;
            lock (_gate)
            {
                var next = Math.Max(0, value);
                var loosened = next == 0 || (_rate > 0 && next > _rate);
                _rate = next;
                _tokens = 0;
                _last = Stopwatch.GetTimestamp();
                if (loosened)
                {
                    toCancel = _rateSignal;
                    _rateSignal = new CancellationTokenSource();
                }
            }
            if (toCancel is not null)
            {
                try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
                toCancel.Dispose();
            }
        }
    }

    internal CancellationToken RateChangeToken
    {
        get { lock (_gate) return _rateSignal.Token; }
    }

    public TimeSpan Reserve(int bytes)
    {
        if (bytes <= 0) return TimeSpan.Zero;
        lock (_gate)
        {
            if (_rate <= 0) return TimeSpan.Zero;
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
            _last = now;
            var capacity = Math.Max(_rate / 4.0, 1);          // at most a quarter second of burst
            _tokens = Math.Min(capacity, _tokens + elapsed * _rate);
            _tokens -= bytes;
            if (_tokens >= 0) return TimeSpan.Zero;
            var seconds = -_tokens / _rate;
            if (!double.IsFinite(seconds) || seconds <= 0) return TimeSpan.Zero;
            return seconds >= MaxSingleDelay.TotalSeconds ? MaxSingleDelay : TimeSpan.FromSeconds(seconds);
        }
    }

    internal TimeSpan Reserve(int bytes, out CancellationToken rateToken)
    {
        if (bytes <= 0)
        {
            rateToken = CancellationToken.None;
            return TimeSpan.Zero;
        }
        lock (_gate)
        {
            rateToken = _rateSignal.Token;
            if (_rate <= 0) return TimeSpan.Zero;
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
            _last = now;
            var capacity = Math.Max(_rate / 4.0, 1);
            _tokens = Math.Min(capacity, _tokens + elapsed * _rate);
            _tokens -= bytes;
            if (_tokens >= 0) return TimeSpan.Zero;
            var seconds = -_tokens / _rate;
            if (!double.IsFinite(seconds) || seconds <= 0) return TimeSpan.Zero;
            return seconds >= MaxSingleDelay.TotalSeconds ? MaxSingleDelay : TimeSpan.FromSeconds(seconds);
        }
    }
}

/// <summary>Combines the global limiter and the per-download limiter: the slower of the two wins.</summary>
public sealed class BandwidthThrottle(TokenBucketSpeedLimiter? global, TokenBucketSpeedLimiter? perDownload)
{
    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (bytes <= 0) return;

        var globalToken = CancellationToken.None;
        var perToken = CancellationToken.None;
        var a = global is not null ? global.Reserve(bytes, out globalToken) : TimeSpan.Zero;
        var b = perDownload is not null ? perDownload.Reserve(bytes, out perToken) : TimeSpan.Zero;
        var delay = a > b ? a : b;
        if (delay <= TimeSpan.Zero) return;

        var wakeToken = a >= b ? globalToken : perToken;
        if (!wakeToken.CanBeCanceled)
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, wakeToken);
        try
        {
            await Task.Delay(delay, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Limit was raised or set to unlimited; continue immediately.
        }
    }
}
