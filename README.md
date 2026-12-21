# WindowsAppClassifier

WindowsAppClassifier is an open-source SDK for Windows application classification and game detection in C# and .NET. It identifies desktop apps running concurrently in the current Windows session and assigns categories such as games, drawing tools, and coding tools.

![Windows application snapshot showing Google Chrome as Browser, Discord as Communication, ShareX as Tool.Capture, and PowerToys as Tool.Utilities.](docs/windows-app-snapshot.png)

## What it provides

- **Running process monitoring.** Get a snapshot of running applications or subscribe to start, stop, and classification changes in real time.
- **Application identification and categorization.** Match executable names (EXE), file metadata, and local platform evidence using bundled and customizable rules. Built-in categories include remote access tools such as Parsec, TeamViewer, and AnyDesk. Unmatched applications are reported as `Unknown`.
- **Game detection.** Identify known running games with the same rules and local evidence used for desktop apps.
- **C# library and localhost HTTP API.** Reference the .NET 10 SDK directly or connect a local service through the optional authenticated API.

The monitor collects no telemetry, usage metrics, or activity history. Optional encrypted diagnostics stay local and are off by default. The Offline edition bundles the executable catalog. The Online edition can fetch that catalog from GitHub on explicit request.

[Offline SDK on NuGet](https://www.nuget.org/packages/WindowsAppClassifier) · [Online SDK on NuGet](https://www.nuget.org/packages/WindowsAppClassifier.Online) · [HTTP API ZIPs on GitHub](https://github.com/i218/WindowsAppClassifier/releases)

[Getting Started](https://github.com/i218/WindowsAppClassifier/wiki/Getting-Started) · [C# SDK](https://github.com/i218/WindowsAppClassifier/wiki/CSharp-SDK) · [Local HTTP API](https://github.com/i218/WindowsAppClassifier/wiki/Local-HTTP-API)

[Documentation Wiki](https://github.com/i218/WindowsAppClassifier/wiki) · [Contributing](CONTRIBUTING.md) · [BSD 3-Clause](LICENSE) · [Third-party notices](catalog/THIRD-PARTY-NOTICES.txt)
