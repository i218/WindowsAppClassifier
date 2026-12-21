# Optional activity status readers

Both SDK editions expose these readers as independent, opt-in C# APIs. Use the returned values as snapshots. Refresh them when the host needs a new observation. Constructing a reader has no external effect.

- `ObsStatusReader` accepts an explicit loopback OBS WebSocket v5 URI, an optional password, and an optional source name. `ReadAsync` queries recording, recording pause, streaming, and the named source's program activity. Source activity describes OBS output composition. Any host responsible for provisioning OBS keeps its existing authentication settings.
- `WasapiCaptureStatusReader.ReadAsync(processId)` observes Core Audio session metadata on available capture endpoints for a process known by the caller. An active session with an unambiguous owner is positive evidence. An explicitly inactive attributed session can report `Inactive`. Missing sessions, incomplete observations, and ambiguous ownership yield `Unknown`. Core Audio enumeration is a point-in-time observation. Refresh following process and device changes.

`Active` and `Inactive` represent specific observed states. `Unknown` covers unavailable or incomplete evidence. `Unsupported` applies to the optional OBS source signal when no source is configured. Audio session activity is independent of call state, in-app mute, and push-to-talk.

These interfaces read metadata and return states. They neither start outputs nor open audio capture streams. Host code should supply OBS credentials at runtime and keep them out of logs.
