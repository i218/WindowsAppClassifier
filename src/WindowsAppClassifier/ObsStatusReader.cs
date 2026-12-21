using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WindowsAppClassifier;

/// <summary>A snapshot of OBS output state and the activity of an optional named source.</summary>
public readonly record struct ObsStatus(ActivityState Recording, ActivityState RecordingPaused, ActivityState Streaming,
    ActivityState SourceActive);

/// <summary>Reads output and source status from an explicitly configured loopback OBS WebSocket v5 endpoint.</summary>
public sealed class ObsStatusReader
{
    private static readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    });
    private readonly Uri _endpoint;
    private readonly string? _password;
    private readonly string? _sourceName;
    private readonly Func<Uri, CancellationToken, Task<WebSocket>> _connect;

    /// <summary>Creates a reader for a literal IPv4 or IPv6 loopback endpoint. The password is optional.</summary>
    /// <param name="endpoint">The local OBS WebSocket URI, such as ws://127.0.0.1:4455.</param>
    /// <param name="password">The password for the existing OBS configuration, if required.</param>
    /// <param name="sourceName">An optional OBS source to query for program activity.</param>
    public ObsStatusReader(Uri endpoint, string? password = null, string? sourceName = null)
        : this(endpoint, password, sourceName, ConnectAsync) { }

    internal ObsStatusReader(Uri endpoint, string? password, string? sourceName,
        Func<Uri, CancellationToken, Task<WebSocket>> connect)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != "ws" || endpoint.UserInfo.Length != 0 ||
            endpoint.Fragment.Length != 0 || endpoint.Query.Length != 0 ||
            !IPAddress.TryParse(endpoint.IdnHost, out var address) || !IPAddress.IsLoopback(address))
        {
            throw new ArgumentException("OBS requires a ws URI with a literal loopback address.", nameof(endpoint));
        }
        _endpoint = endpoint;
        _password = password;
        _sourceName = string.IsNullOrWhiteSpace(sourceName) ? null : sourceName;
        _connect = connect;
    }

    /// <summary>Queries fresh status once. An unavailable or invalid response yields Unknown.</summary>
    public async Task<ObsStatus> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var snapshot = new ObsStatus(SourceActive: _sourceName is null ? ActivityState.Unsupported : ActivityState.Unknown,
            Recording: ActivityState.Unknown, RecordingPaused: ActivityState.Unknown, Streaming: ActivityState.Unknown);
        try
        {
            using var socket = await _connect(_endpoint, token).ConfigureAwait(false);
            var hello = await ReceiveAsync(socket, token).ConfigureAwait(false);
            if (Op(hello) != 0 || !hello.TryGetProperty("d", out var data))
            {
                return snapshot;
            }
            var identify = new Dictionary<string, object> { ["rpcVersion"] = 1, ["eventSubscriptions"] = 0 };
            if (data.TryGetProperty("authentication", out var authentication))
            {
                if (_password is null)
                {
                    return snapshot;
                }
                var secret = Hash(_password + authentication.GetProperty("salt").GetString());
                identify["authentication"] = Hash(secret + authentication.GetProperty("challenge").GetString());
            }
            await SendAsync(socket, new { op = 1, d = identify }, token).ConfigureAwait(false);
            if (Op(await ReceiveAsync(socket, token).ConfigureAwait(false)) != 2)
            {
                return snapshot;
            }

            var record = await QueryAsync(socket, "GetRecordStatus", null, token).ConfigureAwait(false);
            snapshot = snapshot with
            {
                Recording = ReadState(record, "outputActive"),
                RecordingPaused = ReadState(record, "outputPaused")
            };
            var stream = await QueryAsync(socket, "GetStreamStatus", null, token).ConfigureAwait(false);
            snapshot = snapshot with { Streaming = ReadState(stream, "outputActive") };
            if (_sourceName is not null)
            {
                var source = await QueryAsync(socket, "GetSourceActive", new { sourceName = _sourceName }, token)
                    .ConfigureAwait(false);
                snapshot = snapshot with { SourceActive = ReadState(source, "videoActive") };
            }
        }
        catch (Exception error) when (error is WebSocketException or HttpRequestException or IOException or JsonException
            or InvalidOperationException or KeyNotFoundException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        return snapshot;
    }

    private static string Hash(string value) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static async Task<WebSocket> ConnectAsync(Uri endpoint, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(endpoint, Transport, token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<JsonElement> QueryAsync(WebSocket socket, string requestType, object? requestData,
        CancellationToken token)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new Dictionary<string, object> { ["requestType"] = requestType, ["requestId"] = requestId };
        if (requestData is not null)
        {
            request["requestData"] = requestData;
        }
        await SendAsync(socket, new { op = 6, d = request }, token).ConfigureAwait(false);
        var response = await ReceiveAsync(socket, token).ConfigureAwait(false);
        if (Op(response) != 7 || !response.TryGetProperty("d", out var data) ||
            data.GetProperty("requestId").GetString() != requestId ||
            data.GetProperty("requestType").GetString() != requestType ||
            ReadState(data.GetProperty("requestStatus"), "result") != ActivityState.Active)
        {
            return default;
        }
        return data.TryGetProperty("responseData", out var result) ? result : default;
    }

    private static ActivityState ReadState(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => ActivityState.Active,
                JsonValueKind.False => ActivityState.Inactive,
                _ => ActivityState.Unknown
            }
            : ActivityState.Unknown;

    private static int Op(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("op", out var op) &&
        op.ValueKind == JsonValueKind.Number && op.TryGetInt32(out var code) ? code : -1;

    private static Task SendAsync(WebSocket socket, object data, CancellationToken token) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(data)),
            WebSocketMessageType.Text, true, token);

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[65_536];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, offset, buffer.Length - offset), token)
                .ConfigureAwait(false);
            if (result.MessageType != WebSocketMessageType.Text)
            {
                throw new IOException("OBS status response was interrupted.");
            }
            offset += result.Count;
            if (result.EndOfMessage)
            {
                using var document = JsonDocument.Parse(buffer.AsMemory(0, offset));
                return document.RootElement.Clone();
            }
        }
        throw new IOException("OBS status response exceeded the limit.");
    }
}
