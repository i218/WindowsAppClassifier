# WindowsAppClassifier Offline

A C# SDK for identifying and categorizing applications and games running in the current Windows session. Capture the current state or subscribe to changes. The Offline edition bundles the generated rules and the reviewed executable catalog.

![Observed Windows application snapshot from the Offline SDK, showing Chrome as Browser, Discord as Communication, ShareX as Tool.Capture, and PowerToys as Tool.Utilities.](https://raw.githubusercontent.com/i218/WindowsAppClassifier/v1.2.0/docs/windows-app-snapshot.png)

## Install

Use a Windows C# project targeting `net10.0-windows`. Reference one WindowsAppClassifier edition per application.

```powershell
dotnet add package WindowsAppClassifier --version 1.2.1
```

```csharp
using WindowsAppClassifier;

var monitor = new AppMonitor();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var snapshot = await monitor.CaptureAsync(timeout.Token);
```

Application monitoring uses local data and collects no telemetry, usage metrics, or activity history. Local encrypted diagnostics are opt-in. Both SDK editions include optional OBS and WASAPI status readers.

[C# SDK guide](https://github.com/i218/WindowsAppClassifier/wiki/CSharp-SDK) · [Activity status](https://github.com/i218/WindowsAppClassifier/wiki/Activity-Status) · [Optional localhost HTTP API ZIPs](https://github.com/i218/WindowsAppClassifier/releases)
