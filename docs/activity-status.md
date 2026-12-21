# Optional activity status readers

Both SDK editions expose these readers as independent, opt-in C# APIs. Use the returned values as snapshots. Refresh them when the host needs a new observation. Constructing a reader has no external effect.

- `ObsStatusReader` accepts an explicit loopback OBS WebSocket v5 URI, an optional password, and an optional source name. `ReadAsync` queries recording, recording pause, streaming, and the named source's program activity. Source activity describes OBS output composition. Any host responsible for provisioning OBS keeps its existing authentication settings.
- `WasapiCaptureStatusReader.ReadAsync(processId)` observes Core Audio session metadata on available capture endpoints for a process known by the caller. An active session with an unambiguous owner is positive evidence. An explicitly inactive attributed session can report `Inactive`. Missing sessions, incomplete observations, and ambiguous ownership yield `Unknown`. Core Audio enumeration is a point-in-time observation. Refresh following process and device changes.

`Active` and `Inactive` represent specific observed states. `Unknown` covers unavailable or incomplete evidence. `Unsupported` applies to the optional OBS source signal when no source is configured. Audio session activity is independent of call state, in-app mute, and push-to-talk.

These interfaces read metadata and return states. They neither start outputs nor open audio capture streams. Host code should supply OBS credentials at runtime and keep them out of logs.

## OBS status over the local HTTP API

The local API serves the OBS reader to hosts that do not reference the SDK. The route is off by default.

| Variable | Value |
|---|---|
| `WAC_OBS_ENABLED` | `1` maps the route; unset or `0` leaves it unmapped (404). Other values stop the API with exit code 1. |
| `WAC_OBS_ENDPOINT` | A ws URI with a literal loopback address. Default `ws://127.0.0.1:4455`. Other hosts stop the API with exit code 1. |
| `WAC_OBS_PASSWORD` | Optional. The password of the existing OBS WebSocket configuration. |
| `WAC_OBS_SOURCE` | Optional. A source whose program activity is reported as `sourceActive`. |

`GET /v1/activity/obs` takes the same bearer token and loopback checks as the other routes and returns:

```json
{ "observedAtUtc": "2026-01-02T03:04:05+00:00", "recording": "Active", "recordingPaused": "Inactive",
  "streaming": "Inactive", "sourceActive": "Unsupported" }
```

Each value is `Active`, `Inactive`, `Unknown` or `Unsupported`, as described above. OBS that is not running or
rejects the password yields `Unknown`. The API opens at most one OBS connection at a time and reuses a result for
one second, so clients can poll. A request waits for OBS for up to five seconds; a refused connection on Windows
takes about two. The API passes the password only to OBS and does not log it.
