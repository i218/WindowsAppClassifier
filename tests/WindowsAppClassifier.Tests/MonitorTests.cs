using System.Diagnostics;

namespace WindowsAppClassifier.Tests;

public sealed class MonitorTests
{
    [Fact]
    public async Task ObservationOwnsTheScanAndStopsWhenTheReaderBreaks()
    {
        var monitor = new AppMonitor(_ => [new ProcessImage("krita.exe", null, default)]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await foreach (var update in monitor.ObserveAsync(timeout.Token))
        {
            Assert.True(update.IsInitial);
            Assert.Equal(AppCategories.Drawing, Assert.Single(update.Snapshot.Apps).Category);
            break;
        }

        Assert.Null(monitor.Current);
        var snapshot = await monitor.CaptureAsync(timeout.Token);
        Assert.Equal(AppCategories.Drawing, Assert.Single(snapshot.Apps).Category);
        Assert.Null(monitor.Current);
    }

    [Fact]
    public async Task CancellationCompletesObservationAndCancelsAnUnfinishedCapture()
    {
        var monitor = new AppMonitor(_ => []);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var updates = monitor.ObserveAsync(timeout.Token).GetAsyncEnumerator();
        Assert.True(await updates.MoveNextAsync());
        await timeout.CancelAsync();
        Assert.False(await updates.MoveNextAsync());
        Assert.Null(monitor.Current);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => monitor.CaptureAsync(timeout.Token));
    }

    [Fact]
    public async Task ASecondManagedObserverCannotStopTheActiveScan()
    {
        var monitor = new AppMonitor(_ => []);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var active = monitor.ObserveAsync(timeout.Token).GetAsyncEnumerator();
        Assert.True(await active.MoveNextAsync());
        await using var other = monitor.ObserveAsync(timeout.Token).GetAsyncEnumerator();
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.MoveNextAsync().AsTask());
        Assert.NotNull(monitor.Current);
    }

    [Fact]
    public async Task CapturePropagatesAnUnexpectedScanError()
    {
        var monitor = new AppMonitor(_ => throw new FormatException("Synthetic scan error."));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<FormatException>(() => monitor.CaptureAsync(timeout.Token));
        Assert.Null(monitor.Current);
    }

    [Fact]
    public async Task WatchDeduplicatesAndReportsStartStopAndMetadataChanges()
    {
        var code = new ProcessImage("Code.exe", @"C:\one\Code.exe", default);
        var same = code with { Path = @"c:\ONE\CODE.EXE" };
        var another = code with { Path = @"C:\two\Code.exe" };
        var fallback = code with { Path = null };
        ProcessImage[] images = [code, same, another, fallback, fallback];
        var rules = new AppRules([new AppRule("Tool.Custom", Executable: "Code.exe", ProductName: "New")]);
        var monitor = new AppMonitor(_ => Volatile.Read(ref images), rules, TimeSpan.FromMilliseconds(100));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var scan = monitor.RunAsync(deadline.Token);
        try
        {
            await using var watch = monitor.WatchAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await watch.MoveNextAsync());
            Assert.True(watch.Current.IsInitial);
            Assert.Empty(watch.Current.Changes);
            Assert.True(watch.Current.Snapshot.Apps.Length == 3);
            var originalIds = watch.Current.Snapshot.Apps.Select(app => app.Id).ToHashSet();
            var game = new ProcessImage("cs2.exe", @"C:\game\cs2.exe", default);
            Volatile.Write(ref images, [code with { Metadata = new ImageMetadata("New", null, null) }, another, game]);

            Assert.True(await watch.MoveNextAsync());
            Assert.False(watch.Current.IsInitial);
            var changes = watch.Current.Changes;
            Assert.Equal(AppCategories.Game, Assert.Single(changes, c => c.Kind == AppChangeKind.Started).App.Category);
            var updated = Assert.Single(changes, c => c.Kind == AppChangeKind.Updated).App;
            Assert.Equal("Tool.Custom", updated.Category);
            Assert.Contains(updated.Id, originalIds);
            Assert.Contains(Assert.Single(changes, c => c.Kind == AppChangeKind.Stopped).App.Id, originalIds);
        }
        finally
        {
            await deadline.CancelAsync();
            await scan;
        }
        Assert.Null(monitor.Current);
    }

    [Fact]
    public async Task LateAndSlowSubscribersReceiveTheLatestStateWithoutReplay()
    {
        ProcessImage[] images = [];
        var monitor = new AppMonitor(_ => Volatile.Read(ref images), interval: TimeSpan.FromMilliseconds(100));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var scan = monitor.RunAsync(deadline.Token);
        try
        {
            await using var slow = monitor.WatchAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await slow.MoveNextAsync());
            Assert.Empty(slow.Current.Snapshot.Apps);
            Volatile.Write(ref images, [new ProcessImage("krita.exe", null, default)]);
            await WaitForCategory(monitor, AppCategories.Drawing, deadline.Token);
            Volatile.Write(ref images, [new ProcessImage("cs2.exe", null, default)]);
            await WaitForCategory(monitor, AppCategories.Game, deadline.Token);

            Assert.True(await slow.MoveNextAsync());
            Assert.Equal(AppCategories.Game, Assert.Single(slow.Current.Changes).App.Category);
            await using var late = monitor.WatchAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await late.MoveNextAsync());
            Assert.True(late.Current.IsInitial);
            Assert.Empty(late.Current.Changes);
            Assert.Equal(AppCategories.Game, Assert.Single(late.Current.Snapshot.Apps).Category);
        }
        finally
        {
            await deadline.CancelAsync();
            await scan;
        }
    }

    [Fact]
    public async Task ScanFailureKeepsTheLastSnapshotAndWritesOnlyEncryptedDiagnostics()
    {
        var directory = Directory.CreateTempSubdirectory("WacTests-");
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var diagnostics = new EncryptedDiagnostics(directory.FullName, rsa.ExportSubjectPublicKeyInfoPem());
        ProcessImage[]? images = [new ProcessImage("krita.exe", null, default)];
        var monitor = new AppMonitor(_ => Volatile.Read(ref images)
            ?? throw new System.ComponentModel.Win32Exception("Synthetic private process path."),
            interval: TimeSpan.FromMilliseconds(100), diagnostics: diagnostics);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var scan = monitor.RunAsync(deadline.Token);
        try
        {
            await using var watch = monitor.WatchAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await watch.MoveNextAsync());
            Volatile.Write(ref images, null);
            while (directory.GetFiles().Length == 0)
            {
                await Task.Delay(20, deadline.Token);
            }
            var last = Assert.IsType<AppSnapshot>(monitor.Current);
            Assert.Equal(AppCategories.Drawing, Assert.Single(last.Apps).Category);

            Volatile.Write(ref images, []);
            Assert.True(await watch.MoveNextAsync());
            Assert.Equal(AppChangeKind.Stopped, Assert.Single(watch.Current.Changes).Kind);
            Assert.Empty(watch.Current.Snapshot.Apps);
            var files = directory.GetFiles();
            Assert.Equal(2, files.Length);
            Assert.All(files, file =>
            {
                var envelope = File.ReadAllText(file.FullName);
                Assert.DoesNotContain("Synthetic private process path", envelope);
                Assert.DoesNotContain("krita.exe", envelope);
            });
            Assert.False(monitor.DiagnosticWriteFailed);
        }
        finally
        {
            await deadline.CancelAsync();
            await scan;
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void WindowsSourceObservesTheCurrentProcess()
    {
        using var current = Process.GetCurrentProcess();
        var expected = Path.GetFileName(Environment.ProcessPath);
        var images = new WindowsProcessSource().Scan(CancellationToken.None);
        Assert.Contains(images, image => string.Equals(expected, image.Executable, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Environment.ProcessPath, image.Path, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task WaitForCategory(AppMonitor monitor, string category, CancellationToken cancellationToken)
    {
        while (monitor.Current?.Apps.Any(app => app.Category == category) != true)
        {
            await Task.Delay(20, cancellationToken);
        }
    }
}
