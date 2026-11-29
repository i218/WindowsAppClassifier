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
Console.WriteLine("Monitoring the current Windows session. Press Ctrl+C to stop.");
await foreach (var update in monitor.ObserveAsync(stopping.Token))
{
    ApplyLiveState(update);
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
