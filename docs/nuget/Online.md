# WindowsAppClassifier Online

A C# SDK for identifying and categorizing applications and games running in the current Windows session. The Online edition bundles generated rules and lets the host explicitly load the current reviewed executable catalog from GitHub.

The example below shows a snapshot produced by the Offline SDK. Both editions expose the same snapshot API.

![Observed Windows application snapshot from the Offline SDK, showing Chrome as Browser, Discord as Communication, ShareX as Tool.Capture, and PowerToys as Tool.Utilities.](https://raw.githubusercontent.com/i218/WindowsAppClassifier/v1.2.0/docs/windows-app-snapshot.png)

## Install

Use a Windows C# project targeting `net10.0-windows`. Reference one WindowsAppClassifier edition per application.

```powershell
dotnet add package WindowsAppClassifier.Online --version 1.2.1
```

```csharp
using WindowsAppClassifier;

var bundled = new AppRules();
var rules = await bundled.TryWithGitHubCatalogAsync() ?? bundled;
var monitor = new AppMonitor(rules);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var snapshot = await monitor.CaptureAsync(timeout.Token);
```

Each explicit catalog load makes one HTTPS request for the public rule file. The request contains no process data. If the file is unavailable, the example keeps the bundled generated rules. Monitoring uses local data and collects no telemetry, usage metrics, or activity history. Local encrypted diagnostics are opt-in.

[C# SDK guide](https://github.com/i218/WindowsAppClassifier/wiki/CSharp-SDK) · [Privacy and diagnostics](https://github.com/i218/WindowsAppClassifier/wiki/Privacy-and-Diagnostics) · [Optional localhost HTTP API ZIPs](https://github.com/i218/WindowsAppClassifier/releases)
