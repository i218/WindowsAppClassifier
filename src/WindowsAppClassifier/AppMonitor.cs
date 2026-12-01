using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace WindowsAppClassifier;

/// <summary>An observed running application, without process IDs or executable paths.</summary>
/// <param name="Id">An opaque identifier stable while the application remains in the monitor's snapshots.</param>
/// <param name="DisplayName">The application name selected by classification.</param>
/// <param name="Category">The category selected by classification.</param>
public sealed record RunningApp(Guid Id, string DisplayName, string Category)
{
    /// <summary>Gets local Steam metadata when the executable matches an installation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SteamAppInfo? Steam { get; init; }

    /// <summary>Gets local Epic metadata when the executable matches an installation.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EpicAppInfo? Epic { get; init; }

    /// <summary>Gets the package family reported by Windows when the process has an unambiguous package identity.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackageFamilyName { get; init; }

    /// <summary>Gets matching predefined NVIDIA driver metadata when the optional local provider is enabled.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NvidiaProfileInfo? Nvidia { get; init; }
}
/// <summary>The complete application state at the time of a successful scan.</summary>
/// <param name="ObservedAtUtc">The time of the scan in UTC.</param>
/// <param name="Apps">The applications found in the monitored Windows session.</param>
public sealed record AppSnapshot(DateTimeOffset ObservedAtUtc, ImmutableArray<RunningApp> Apps);
/// <summary>The type of change observed between delivered snapshots.</summary>
public enum AppChangeKind
{
    /// <summary>An application appeared in the snapshot.</summary>
    Started,
    /// <summary>An application disappeared from the snapshot.</summary>
    Stopped,
    /// <summary>An application's classification or metadata changed.</summary>
    Updated
}
/// <summary>A change to one application between delivered snapshots.</summary>
/// <param name="Kind">The type of change.</param>
/// <param name="App">The current application record, or the last known record when it stopped.</param>
public sealed record AppChange(AppChangeKind Kind, RunningApp App);
/// <summary>A complete snapshot and changes relative to the last delivered snapshot.</summary>
/// <param name="Snapshot">The current state.</param>
/// <param name="IsInitial">Whether this is the first update delivered to this subscriber.</param>
/// <param name="Changes">The changes since the previous delivery. Empty for the initial snapshot.</param>
public sealed record AppUpdate(AppSnapshot Snapshot, bool IsInitial, ImmutableArray<AppChange> Changes);

/// <summary>Observes running applications in the current Windows session.</summary>
public sealed class AppMonitor
{
    private readonly AppRules _rules;
    private readonly TimeSpan _interval;
    private readonly EncryptedDiagnostics? _diagnostics;
    private readonly LocalSteamProvider? _steam;
    private readonly LocalEpicProvider? _epic;
    private readonly LocalNvidiaProvider? _nvidia;
    private readonly Func<CancellationToken, IReadOnlyList<ProcessImage>> _scan;
    private readonly object _gate = new();
    private readonly HashSet<Channel<AppSnapshot>> _subscribers = [];
    private Dictionary<ImageIdentity, RunningApp> _previous = new(ImageIdentityComparer.Instance);
    private AppSnapshot? _current;
    private int _running;
    private int _diagnosticWriteFailed;

    /// <summary>Creates an application monitor. No scan starts until a read or run method is called.</summary>
    /// <param name="rules">The classification rules. Null uses the default rules and bundled catalog.</param>
    /// <param name="interval">The delay between scans, from 100 milliseconds to one minute. Defaults to one second.</param>
    /// <param name="diagnostics">The optional encrypted diagnostics writer. Null disables diagnostic recording.</param>
    public AppMonitor(AppRules? rules = null, TimeSpan? interval = null, EncryptedDiagnostics? diagnostics = null)
        : this(includeNvidiaProfiles: false, rules, interval, diagnostics)
    {
    }

    /// <summary>Creates an application monitor with optional access to predefined NVIDIA driver profiles.</summary>
    /// <param name="includeNvidiaProfiles">Whether to query the installed NVIDIA driver for profile matches.</param>
    /// <param name="rules">The classification rules. Null uses the default rules and bundled catalog.</param>
    /// <param name="interval">The delay between scans, from 100 milliseconds to one minute.</param>
    /// <param name="diagnostics">The optional encrypted diagnostics writer. Null disables recording.</param>
    public AppMonitor(bool includeNvidiaProfiles, AppRules? rules = null, TimeSpan? interval = null,
        EncryptedDiagnostics? diagnostics = null)
        : this(includeNvidiaProfiles, includeMinecraftJava: false, rules, interval, diagnostics)
    {
    }

    /// <summary>Creates a monitor with optional local platform and Minecraft Java evidence.</summary>
    /// <param name="includeNvidiaProfiles">Whether to query predefined NVIDIA driver profiles.</param>
    /// <param name="includeMinecraftJava">Whether to inspect Java launch targets locally for Minecraft client evidence.</param>
    /// <param name="rules">The classification rules. Null uses the default rules and bundled catalog.</param>
    /// <param name="interval">The delay between scans, from 100 milliseconds to one minute.</param>
    /// <param name="diagnostics">The optional encrypted diagnostics writer. Null disables recording.</param>
    public AppMonitor(bool includeNvidiaProfiles, bool includeMinecraftJava, AppRules? rules = null,
        TimeSpan? interval = null, EncryptedDiagnostics? diagnostics = null)
        : this(new WindowsProcessSource(includeMinecraftJava).Scan, rules, interval, diagnostics, new LocalSteamProvider(),
            new LocalEpicProvider(), includeNvidiaProfiles ? new LocalNvidiaProvider() : null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows is required.");
        }
    }

    internal AppMonitor(Func<CancellationToken, IReadOnlyList<ProcessImage>> scan,
        AppRules? rules = null, TimeSpan? interval = null, EncryptedDiagnostics? diagnostics = null,
        LocalSteamProvider? steam = null, LocalEpicProvider? epic = null, LocalNvidiaProvider? nvidia = null)
    {
        _scan = scan;
        _rules = rules ?? new AppRules();
        _interval = interval ?? TimeSpan.FromSeconds(1);
        _diagnostics = diagnostics;
        _steam = steam;
        _epic = epic;
        _nvidia = nvidia;

        if (_interval < TimeSpan.FromMilliseconds(100) || _interval > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(interval));
        }
    }

    /// <summary>Gets the last successful snapshot, or null before the first scan and after shutdown.</summary>
    public AppSnapshot? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>Gets whether an encrypted diagnostic write failed or exceeded its limit.</summary>
    public bool DiagnosticWriteFailed => Volatile.Read(ref _diagnosticWriteFailed) != 0;

    /// <summary>Runs the scan loop for a host that manages its lifetime independently of subscribers.</summary>
    /// <param name="cancellationToken">Stops the scan loop and completes its subscriptions.</param>
    public Task RunAsync(CancellationToken cancellationToken) => TryBeginRun()
        ? RunCoreAsync(cancellationToken)
        : Task.FromException(new InvalidOperationException("The monitor already has an active scan loop."));

    /// <summary>Starts a scan loop and streams updates. Disposing the enumeration stops the loop.</summary>
    /// <param name="cancellationToken">Stops observation and completes the stream.</param>
    /// <exception cref="InvalidOperationException">The monitor already has an active scan loop.</exception>
    public async IAsyncEnumerable<AppUpdate> ObserveAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!TryBeginRun())
        {
            throw new InvalidOperationException("The monitor already has an active scan loop.");
        }

        // Register before starting so that even an immediately failing scan completes this subscription.
        await using var subscription = WatchAsync().GetAsyncEnumerator();
        var next = subscription.MoveNextAsync();
        var scan = RunCoreAsync(lifetime.Token);
        try
        {
            while (await next.ConfigureAwait(false))
            {
                yield return subscription.Current;
                next = subscription.MoveNextAsync();
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await scan.ConfigureAwait(false);
        }
    }

    /// <summary>Waits for one successful snapshot and stops the scan loop before returning.</summary>
    /// <param name="cancellationToken">Cancels the capture if no snapshot is ready.</param>
    /// <exception cref="InvalidOperationException">The monitor already has an active scan loop.</exception>
    public async Task<AppSnapshot> CaptureAsync(CancellationToken cancellationToken = default)
    {
        await foreach (var update in ObserveAsync(cancellationToken).ConfigureAwait(false))
        {
            return update.Snapshot;
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("The monitor completed without a snapshot.");
    }

    private bool TryBeginRun() => Interlocked.CompareExchange(ref _running, 1, 0) == 0;

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            var unavailable = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<ProcessImage>? images = null;
                try
                {
                    images = _scan(cancellationToken);
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
                {
                    if (!unavailable)
                    {
                        WriteDiagnostic(DiagnosticCode.ScanUnavailable);
                        unavailable = true;
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (images is not null)
                {
                    if (unavailable)
                    {
                        WriteDiagnostic(DiagnosticCode.ScanRestored);
                        unavailable = false;
                    }
                    Publish(images, cancellationToken);
                }

                await Task.Delay(_interval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation is the normal way to stop and release the monitor.
        }
        finally
        {
            lock (_gate)
            {
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryComplete();
                }
                _subscribers.Clear();
                _previous.Clear();
                _current = null;
            }
            _nvidia?.Clear();
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>Subscribes to a separately managed scan loop without starting or stopping it.</summary>
    /// <param name="cancellationToken">Cancels this subscription only.</param>
    public async IAsyncEnumerable<AppUpdate> WatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var updates = Channel.CreateBounded<AppSnapshot>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        lock (_gate)
        {
            _subscribers.Add(updates);
            if (_current is not null)
            {
                updates.Writer.TryWrite(_current);
            }
        }

        try
        {
            AppSnapshot? last = null;
            await foreach (var snapshot in updates.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return new AppUpdate(snapshot, last is null, Diff(last, snapshot));
                last = snapshot;
            }
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(updates);
            }
        }
    }

    private void Publish(IReadOnlyList<ProcessImage> images, CancellationToken cancellationToken)
    {
        var steamCatalog = _steam?.GetCatalog(cancellationToken);
        var epicCatalog = _epic?.GetCatalog(cancellationToken);
        var nvidiaProfiles = _nvidia?.ReadCurrent(images, cancellationToken);
        var current = new Dictionary<ImageIdentity, RunningApp>(ImageIdentityComparer.Instance);
        foreach (var image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = image.IsMinecraftJava
                ? new ImageIdentity(MinecraftJavaClient.DisplayName, IsPath: false, IsMinecraftJava: true)
                : new ImageIdentity(image.Path ?? image.Executable, image.Path is not null);
            if (current.ContainsKey(identity))
            {
                continue;
            }

            var steam = image.IsMinecraftJava ? null : steamCatalog?.Find(image.Path);
            var epic = image.IsMinecraftJava ? null : epicCatalog?.Find(image.Path);
            NvidiaProfileInfo? nvidia = null;
            if (!image.IsMinecraftJava && image.Path is { } path)
            {
                nvidiaProfiles?.TryGetValue(path, out nvidia);
            }
            var (displayName, category) = _rules.Classify(image, steam, epic, nvidia);
            var id = _previous.TryGetValue(identity, out var previous) ? previous.Id : Guid.NewGuid();
            current.Add(identity, new RunningApp(id, displayName, category)
            {
                Steam = steam,
                Epic = epic,
                PackageFamilyName = image.PackageFamilyName,
                Nvidia = nvidia
            });
        }

        var changed = _current is null || current.Count != _previous.Count
            || current.Any(pair => !_previous.TryGetValue(pair.Key, out var previous) || previous != pair.Value);
        _previous = current;
        var snapshot = new AppSnapshot(DateTimeOffset.UtcNow,
            current.Values.OrderBy(app => app.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(app => app.Id).ToImmutableArray());

        lock (_gate)
        {
            _current = snapshot;
            if (changed)
            {
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryWrite(snapshot);
                }
            }
        }
    }

    private static ImmutableArray<AppChange> Diff(AppSnapshot? previous, AppSnapshot current)
    {
        if (previous is null)
        {
            return [];
        }

        var previousById = previous.Apps.ToDictionary(app => app.Id);
        var currentIds = current.Apps.Select(app => app.Id).ToHashSet();
        var changes = ImmutableArray.CreateBuilder<AppChange>();
        foreach (var app in previous.Apps)
        {
            if (!currentIds.Contains(app.Id))
            {
                changes.Add(new AppChange(AppChangeKind.Stopped, app));
            }
        }

        foreach (var app in current.Apps)
        {
            if (!previousById.TryGetValue(app.Id, out var oldApp))
            {
                changes.Add(new AppChange(AppChangeKind.Started, app));
            }
            else if (oldApp != app)
            {
                changes.Add(new AppChange(AppChangeKind.Updated, app));
            }
        }
        return changes.ToImmutable();
    }

    private void WriteDiagnostic(DiagnosticCode code)
    {
        if (_diagnostics is not null && !_diagnostics.TryWrite(code))
        {
            Volatile.Write(ref _diagnosticWriteFailed, 1);
        }
    }

    private readonly record struct ImageIdentity(string Value, bool IsPath, bool IsMinecraftJava = false);

    private sealed class ImageIdentityComparer : IEqualityComparer<ImageIdentity>
    {
        internal static readonly ImageIdentityComparer Instance = new();

        public bool Equals(ImageIdentity a, ImageIdentity b) =>
            a.IsPath == b.IsPath && a.IsMinecraftJava == b.IsMinecraftJava
                && StringComparer.OrdinalIgnoreCase.Equals(a.Value, b.Value);

        public int GetHashCode(ImageIdentity value) =>
            HashCode.Combine(value.IsPath, value.IsMinecraftJava,
                StringComparer.OrdinalIgnoreCase.GetHashCode(value.Value));
    }
}
