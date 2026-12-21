using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WindowsAppClassifier.Tests;

public sealed class ActivityStatusTests
{
    private static readonly Uri Loopback = new("ws://127.0.0.1:4455");

    [Fact]
    public async Task ObsReadsThreeIndependentSignalsUsingOnlyStatusRequests()
    {
        using var socket = new FakeObs("""
            {"op":0,"d":{"authentication":{"salt":"test-salt","challenge":"test-challenge"}}}
            """);
        var reader = new ObsStatusReader(Loopback, "test-password", "Demo Source", (_, _) => Task.FromResult<WebSocket>(socket));
        var result = await reader.ReadAsync();
        Assert.Equal(new ObsStatus(ActivityState.Active, ActivityState.Active, ActivityState.Inactive,
            ActivityState.Active), result);
        Assert.Equal(new[] { "GetRecordStatus", "GetStreamStatus", "GetSourceActive" }, socket.Requests);
        Assert.Equal("zBIloly70ANx+T9nUkQVuTCqTUuHtfrqEdn8XDQ3m/s=", socket.Authentication);
    }

    [Fact]
    public async Task ObsReportsMissingFieldsAndUnavailableTransportAsUnknown()
    {
        using var socket = new FakeObs("""{"op":0,"d":{}}""", omitRecordPause: true);
        var first = true;
        var reader = new ObsStatusReader(Loopback, null, null, (_, _) =>
        {
            if (!first)
            {
                return Task.FromException<WebSocket>(new WebSocketException());
            }
            first = false;
            return Task.FromResult<WebSocket>(socket);
        });
        var result = await reader.ReadAsync();
        Assert.Equal(new ObsStatus(ActivityState.Active, ActivityState.Unknown, ActivityState.Inactive,
            ActivityState.Unsupported), result);
        Assert.Equal(new ObsStatus(ActivityState.Unknown, ActivityState.Unknown, ActivityState.Unknown,
            ActivityState.Unsupported), await reader.ReadAsync());

        var unavailable = new ObsStatusReader(Loopback, null, "Demo Source", (_, _) =>
            Task.FromException<WebSocket>(new WebSocketException()));
        Assert.Equal(default, await unavailable.ReadAsync());
        Assert.Throws<ArgumentException>(() => new ObsStatusReader(new Uri("ws://192.0.2.5:4455")));
    }

    [Fact]
    public async Task WasapiRequiresExplicitAttributableSessionEvidence()
    {
        var reader = new WasapiCaptureStatusReader((pid, _) => WasapiCaptureSessions.Evaluate(pid,
            [new(1, 1), new(2, 0), new(3, 2), new(4, 1), new(null, 1)]));
        Assert.Equal(ActivityState.Active, await reader.ReadAsync(1));
        Assert.Equal(ActivityState.Unknown, await reader.ReadAsync(2));
        Assert.Equal(ActivityState.Unknown, await reader.ReadAsync(3));
        Assert.Equal(ActivityState.Unknown, await reader.ReadAsync(5));

        var explicitInactive = new WasapiCaptureStatusReader((pid, _) =>
            WasapiCaptureSessions.Evaluate(pid, [new(pid, 0)]));
        Assert.Equal(ActivityState.Inactive, await explicitInactive.ReadAsync(2));
        var unavailable = new WasapiCaptureStatusReader((_, _) => throw new COMException());
        Assert.Equal(ActivityState.Unknown, await unavailable.ReadAsync(2));
    }

    private sealed class FakeObs(string hello, bool omitRecordPause = false) : WebSocket
    {
        private readonly Queue<string> _responses = new([hello]);
        public List<string> Requests { get; } = [];
        public string? Authentication { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus code, string? description, CancellationToken token) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus code, string? description, CancellationToken token) => Task.CompletedTask;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
        {
            var response = Encoding.UTF8.GetBytes(_responses.Dequeue());
            response.CopyTo(buffer.AsSpan());
            return Task.FromResult(new WebSocketReceiveResult(response.Length, WebSocketMessageType.Text, true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType kind, bool end, CancellationToken token)
        {
            using var document = JsonDocument.Parse(buffer.AsMemory());
            var d = document.RootElement.GetProperty("d");
            if (document.RootElement.GetProperty("op").GetInt32() == 1)
            {
                Authentication = d.TryGetProperty("authentication", out var auth) ? auth.GetString() : null;
                Assert.Equal(0, d.GetProperty("eventSubscriptions").GetInt32());
                _responses.Enqueue("""{"op":2,"d":{"negotiatedRpcVersion":1}}""");
                return Task.CompletedTask;
            }
            var requestType = d.GetProperty("requestType").GetString()!;
            Requests.Add(requestType);
            object response = requestType switch
            {
                "GetRecordStatus" when omitRecordPause => new { outputActive = true },
                "GetRecordStatus" => new { outputActive = true, outputPaused = true },
                "GetStreamStatus" => new { outputActive = false },
                "GetSourceActive" => new { videoActive = true },
                _ => throw new InvalidOperationException("Unexpected OBS request")
            };
            _responses.Enqueue(JsonSerializer.Serialize(new
            {
                op = 7,
                d = new { requestType, requestId = d.GetProperty("requestId").GetString(),
                    requestStatus = new { result = true }, responseData = response }
            }));
            return Task.CompletedTask;
        }
    }
}
