namespace WindowsAppClassifier.Api;

/// <summary>The body of <c>GET /v1/activity/obs</c>.</summary>
internal sealed record ObsActivity(DateTimeOffset ObservedAtUtc, ActivityState Recording, ActivityState RecordingPaused,
    ActivityState Streaming, ActivityState SourceActive);

/// <summary>
/// Serves OBS status to API clients from at most one OBS connection at a time. A result younger than
/// <c>maxAge</c> is reused, so polling clients do not open a WebSocket per request.
/// </summary>
internal sealed class ObsActivityCache(Func<CancellationToken, Task<ObsStatus>> read, TimeSpan maxAge,
    TimeProvider? time = null) : IDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ObsActivity? _last;

    public async Task<ObsActivity> ReadAsync(CancellationToken cancellationToken)
    {
        if (Fresh(Volatile.Read(ref _last)) is { } cached)
        {
            return cached;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Fresh(Volatile.Read(ref _last)) is { } shared)
            {
                return shared;
            }
            var status = await read(cancellationToken).ConfigureAwait(false);
            var activity = new ObsActivity(_time.GetUtcNow(), status.Recording, status.RecordingPaused,
                status.Streaming, status.SourceActive);
            Volatile.Write(ref _last, activity);
            return activity;
        }
        finally
        {
            _gate.Release();
        }
    }

    private ObsActivity? Fresh(ObsActivity? activity) =>
        activity is not null && _time.GetUtcNow() - activity.ObservedAtUtc < maxAge ? activity : null;

    public void Dispose() => _gate.Dispose();
}
