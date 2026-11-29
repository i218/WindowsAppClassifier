# WindowsAppClassifier

A C#/.NET SDK for detecting and classifying applications running concurrently in a Windows session. It identifies games, drawing tools, coding tools, and other applications using executable names, file metadata, and extensible rules.

Use the SDK directly in C# or enable the separate localhost HTTP API for other local services. Both expose live snapshots and change events. The SDK collects no telemetry, usage metrics, or activity history.

## Build and run

Use Windows and the .NET 10 SDK. The core uses the .NET standard library and Windows APIs. The optional HTTP API uses ASP.NET Core.

```powershell
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
dotnet build WindowsAppClassifier.sln -c Release
dotnet test WindowsAppClassifier.sln -c Release --no-build
dotnet run --project examples/DirectIntegration
```

Dependency restore may contact configured NuGet sources during the build. The running monitor makes no outbound requests.

## C# integration

Reference [WindowsAppClassifier.csproj](src/WindowsAppClassifier/WindowsAppClassifier.csproj) from a project targeting `net10.0-windows`. See the [console example](examples/DirectIntegration/Program.cs) for a complete integration with Ctrl+C shutdown.

```csharp
using WindowsAppClassifier;

var monitor = new AppMonitor();
using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
var scan = monitor.RunAsync(lifetime.Token);
try
{
    await foreach (var update in monitor.WatchAsync(lifetime.Token))
    {
        PublishToLocalConsumer(update.Snapshot, update.Changes);
    }
}
catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
{
}
finally
{
    await lifetime.CancelAsync();
    await scan;
}
```

- `Current` returns the last successful snapshot. It is `null` before the first successful scan and after shutdown. An unsuccessful scan preserves the previous snapshot and its observation time.
- The default delay after a scan is one second. Set `interval` to a value between 100 milliseconds and one minute. Scanning runs off the UI context. Dispatch notifications to the UI thread if your application requires it.
- A subscription starts with a full snapshot and an empty change list. Later updates report `Started`, `Stopped`, and `Updated` relative to the last delivered snapshot. Each subscriber holds at most one pending snapshot, so a slow consumer may miss intermediate states. Subscribe again after restarting the monitor.
- Each record has an opaque ID, a display name, a category, and optional local provider metadata. The ID lasts until the app disappears from a successful snapshot or the monitor stops. Snapshots and events omit PIDs, full paths, launch arguments, and raw EXE version resources.

## Categories and rules

Built-in categories include `Game`, `Tool.Drawing`, `Tool.Coding`, `Tool.Capture`, `Tool.Customization`, `Tool.GameEmulation`, `Tool.Gaming`, `Browser`, `Communication`, `Media`, `Productivity`, and `System`. Apps without a match are reported as `Unknown`. Custom categories use dot-separated alphanumeric segments.

Pass rules to `new AppRules(customRules)` or load them with `AppRules.FromJson(stream)`. The first matching user rule wins within the user rule list. All specified fields must match case-insensitively. `executable` takes the file name including its extension. `productName`, `companyName`, and `originalFilename` come from EXE version resources.

```json
[
  {
    "category": "Tool.Drawing",
    "displayName": "My Drawing App",
    "executable": "MyDrawingApp.exe",
    "companyName": "My Studio"
  }
]
```

The SDK checks a confirmed Steam game type first, then custom and built-in rules, then a confirmed Epic game if there is no Steam match, and finally the bundled rules. `AppRules.WithCatalog(stream)` substitutes a local JSON catalog. Use `includeImportedCatalog: false` to disable the bundled catalog. See the [rule examples](examples/rules.json) and [catalog maintenance guide](tools/catalog/README.md).

## Optional localhost HTTP API

Run `src/WindowsAppClassifier.Api` in the Windows session you want to observe. The server starts only with `WAC_API_ENABLED=1`. It requires an explicit port and a 64-character hexadecimal bearer token. Choose an available port for this instance.

```powershell
$env:WAC_API_ENABLED = '1'
$env:WAC_API_PORT = Read-Host 'Local API port'
$env:WAC_API_TOKEN = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
dotnet run --project src/WindowsAppClassifier.Api --no-launch-profile
```

Set `WAC_RULES_FILE` or `WAC_CATALOG_FILE` to an absolute local JSON path if needed. Pass the token to your client through protected configuration and send it as `Authorization: Bearer <token>`.

| Endpoint | Behavior |
| --- | --- |
| `GET /v1/snapshot` | Returns the current snapshot as JSON. Returns HTTP 503 before the first successful scan. |
| `GET /v1/events` | Sends an initial `snapshot` event and then `change` events, each containing the current snapshot and changes. Reconnecting sends a fresh initial snapshot. |

The API binds to IPv4 loopback at `127.0.0.1`. It checks the client address and `Host` header, rejects requests with `Origin`, and disables request logging and response caching. Use a trusted machine, keep the token private, and do not forward the port. Restart the API to rotate the token.

## Local providers

Providers read local installation data from fixed drives and refresh it in memory about once a minute. A match identifies an installation by the running executable's location. The launcher that started the process remains unknown.

| Provider | Local sources | Metadata exposed |
| --- | --- | --- |
| Steam | Windows registry, `libraryfolders.vdf`, `appmanifest_*.acf`, and cached `appinfo.vdf` versions 39–42 | `RunningApp.Steam` includes AppID, name, type, genre IDs, and tag IDs when available. |
| Epic Games Store | Epic launcher `.item` manifests and `LauncherInstalled.dat` | `RunningApp.Epic` includes the catalog namespace, catalog item ID, artifact name, display name, and a confirmed game flag. |

Steam rules can match `steamAppId`, `steamType`, `steamGenreId`, or `steamTagId`. The provider exposes IDs from the local cache. See the [AppInfo format notes](https://github.com/xPaw/SteamAppInfo#appinfovdf).

Epic requires a completed installation with an explicit `games` category and a matching launch executable or declared main-window process inside the installation directory. An unambiguous helper executable can receive Epic metadata while keeping its usual category. Add-ons, plugins, and other explicitly non-game entries cannot establish `Game`. The local installation index can recover a stale location when all three IDs match a single candidate path.

## Privacy and diagnostics

The monitor keeps only the state required for live snapshots and events. It does not send data, collect usage statistics, or keep an activity timeline. Connected services are responsible for consent, access controls, retention, deletion, and transfer if they choose to store what they receive.

Encrypted diagnostic logging is optional and off by default. It records only scan availability codes and UTC timestamps. It omits process details, paths, exception text, tokens, and requests. Logging failures have no plaintext fallback.

- For C# hosts, an operator can supply `new EncryptedDiagnostics(existingLocalDirectory, publicKeyPem)` through the `diagnostics` parameter. Omit the parameter to disable logging.
- For the API, set `WAC_DIAGNOSTICS_ENABLED=1`, `WAC_DIAGNOSTICS_DIR`, and `WAC_DIAGNOSTICS_PUBLIC_KEY_PEM`. Set `WAC_DIAGNOSTICS_ENABLED=0` to disable logging even when the directory and key are configured. For compatibility, the configured pair enables it when the switch is unset. Restart the API after a configuration change.
- For project-operated deployments, the operator supplies the project's public key through trusted configuration outside the checkout and package. The writer accepts one RSA SPKI `PUBLIC KEY` PEM block with at least 2048 bits. The private key stays in the owner's restricted storage outside the monitor and API. Keys and logs are kept out of Git and are not distributed to developers or connected services. Use a dedicated directory on a fixed local drive with restricted access and no cloud sync.

Each record uses a fresh AES-256-GCM key wrapped with RSA-OAEP-SHA256. The one-line JSON envelope contains `version`, `keyId` (uppercase SHA-256 of the DER SPKI), and Base64 values for `wrappedKey`, `nonce`, `tag`, and `ciphertext`. Version 1 uses the UTF-8 bytes of `WindowsAppClassifier.Diagnostics.v1` as authenticated associated data. An authorized reader uses the private key corresponding to `keyId` and verifies the authentication tag before reading `atUtc` and `code`. A writer instance allows up to 128 attempts. `DiagnosticWriteFailed` reports a failed write or exhausted limit. The operator sets retention and removes old files.

Encryption protects saved content while the recipient key remains private. The file count, sizes, and filesystem timestamps remain visible to anyone with directory access. The public key does not establish a writer's identity. An attacker who can replace the configured public key can expose future entries. A compromised OS or process can access data in memory or localhost traffic. Local file validation rejects UNC paths, network drives, and reparse points in normal operation. It cannot prevent filesystem races by a privileged attacker.

## Detection limits

- Monitoring is limited to the observer's Windows session. Run it in the target interactive session to observe a desktop. Normal operation uses limited process-query privileges.
- Processes with the same full executable path collapse into one record. If Windows withholds the path, the monitor groups the name-only observation separately. Different EXEs from the same product can appear separately.
- The monitor reads no process memory, command lines, window titles, keyboard input, or screen content. It does not identify which application is in focus or infer what a user is doing.
- Names and file metadata can be spoofed. Do not use classifications for authorization. Short-lived processes between scans may be missed.

## License

The project's code and documentation use the BSD 3-Clause License. Retain the copyright notice and original repository link when redistributing source or binaries. Third-party catalog data retain their own terms. [Project license](LICENSE) · [Third-party notices](catalog/THIRD-PARTY-NOTICES.txt)
