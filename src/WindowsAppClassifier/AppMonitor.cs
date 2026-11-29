using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace WindowsAppClassifier;

public sealed record RunningApp(Guid Id, string DisplayName, string Category)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SteamAppInfo? Steam { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EpicAppInfo? Epic { get; init; }
}
public sealed record AppSnapshot(DateTimeOffset ObservedAtUtc, ImmutableArray<RunningApp> Apps);
public enum AppChangeKind { Started, Stopped, Updated }
public sealed record AppChange(AppChangeKind Kind, RunningApp App);
public sealed record AppUpdate(AppSnapshot Snapshot, bool IsInitial, ImmutableArray<AppChange> Changes);

public sealed class AppMonitor
{
    private readonly AppRules _rules;
    private readonly TimeSpan _interval;
    private readonly EncryptedDiagnostics? _diagnostics;
    private readonly LocalSteamProvider? _steam;
    private readonly LocalEpicProvider? _epic;
    private readonly Func<CancellationToken, IReadOnlyList<ProcessImage>> _scan;
    private readonly object _gate = new();
    private readonly HashSet<Channel<AppSnapshot>> _subscribers = [];
    private Dictionary<ImageIdentity, RunningApp> _previous = new(ImageIdentityComparer.Instance);
    private AppSnapshot? _current;
    private int _running;
    private int _diagnosticWriteFailed;

    public AppMonitor(AppRules? rules = null, TimeSpan? interval = null, EncryptedDiagnostics? diagnostics = null)
        : this(new WindowsProcessSource().Scan, rules, interval, diagnostics, new LocalSteamProvider(), new LocalEpicProvider())
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows is required.");
        }
    }

    internal AppMonitor(Func<CancellationToken, IReadOnlyList<ProcessImage>> scan,
        AppRules? rules = null, TimeSpan? interval = null, EncryptedDiagnostics? diagnostics = null,
        LocalSteamProvider? steam = null, LocalEpicProvider? epic = null)
    {
        _scan = scan;
        _rules = rules ?? new AppRules();
        _interval = interval ?? TimeSpan.FromSeconds(1);
        _diagnostics = diagnostics;
        _steam = steam;
        _epic = epic;

        if (_interval < TimeSpan.FromMilliseconds(100) || _interval > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(interval));
        }
    }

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

    public bool DiagnosticWriteFailed => Volatile.Read(ref _diagnosticWriteFailed) != 0;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            throw new InvalidOperationException("The monitor already has an active scan loop.");
        }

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
            Volatile.Write(ref _running, 0);
        }
    }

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
        var current = new Dictionary<ImageIdentity, RunningApp>(ImageIdentityComparer.Instance);
        foreach (var image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = new ImageIdentity(image.Path ?? image.Executable, image.Path is not null);
            if (current.ContainsKey(identity))
            {
                continue;
            }

            var steam = steamCatalog?.Find(image.Path);
            var epic = epicCatalog?.Find(image.Path);
            var (displayName, category) = _rules.Classify(image, steam, epic);
            var id = _previous.TryGetValue(identity, out var previous) ? previous.Id : Guid.NewGuid();
            current.Add(identity, new RunningApp(id, displayName, category) { Steam = steam, Epic = epic });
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

    private readonly record struct ImageIdentity(string Value, bool IsPath);

    private sealed class ImageIdentityComparer : IEqualityComparer<ImageIdentity>
    {
        internal static readonly ImageIdentityComparer Instance = new();

        public bool Equals(ImageIdentity a, ImageIdentity b) =>
            a.IsPath == b.IsPath && StringComparer.OrdinalIgnoreCase.Equals(a.Value, b.Value);

        public int GetHashCode(ImageIdentity value) =>
            HashCode.Combine(value.IsPath, StringComparer.OrdinalIgnoreCase.GetHashCode(value.Value));
    }
}
