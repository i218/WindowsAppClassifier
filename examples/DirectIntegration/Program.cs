using WindowsAppClassifier;

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};

var rules = new AppRules([
    new AppRule(AppCategories.Drawing, "My Drawing App", "MyDrawingApp.exe",
        CompanyName: "My Studio")
]);
var monitor = new AppMonitor(rules);
var scan = monitor.RunAsync(stopping.Token);

Console.WriteLine("Monitoring the current Windows session. Press Ctrl+C to stop.");
try
{
    await foreach (var update in monitor.WatchAsync(stopping.Token))
    {
        ApplyLiveState(update);
    }
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
}
finally
{
    stopping.Cancel();
    await scan;
}

static void ApplyLiveState(AppUpdate update)
{
    // Example decision for a host scheduler. Neither the snapshot nor its changes are logged.
    var deferNonUrgentWork = update.Snapshot.Apps.Any(app => app.Category == AppCategories.Game);
    if (deferNonUrgentWork)
    {
        return;
    }

    // Run any pending non-urgent host work here.
}
