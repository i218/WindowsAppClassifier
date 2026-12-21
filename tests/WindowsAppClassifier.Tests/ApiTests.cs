using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using WindowsAppClassifier.Api;

namespace WindowsAppClassifier.Tests;

public sealed class ApiTests
{
    [Fact]
    public async Task LoopbackApiRejectsUnauthorizedRequestsAndStreamsLiveChanges()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ProcessImage[] images = [new ProcessImage("cs2.exe", @"C:\Private\cs2.exe", default)];
        var monitor = new AppMonitor(_ => Volatile.Read(ref images), interval: TimeSpan.FromMilliseconds(100));
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var app = LocalApi.Create(new ApiSettings(0, token), monitor);
        await app.StartAsync(deadline.Token);

        try
        {
            var address = Assert.Single(app.Urls);
            Assert.Equal("127.0.0.1", new Uri(address).Host);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(address) };

            using var noAuth = await client.GetAsync("/v1/snapshot", deadline.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);
            Assert.Equal("Bearer", Assert.Single(noAuth.Headers.WwwAuthenticate).Scheme);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            using var badAuth = await client.GetAsync("/v1/events", deadline.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, badAuth.StatusCode);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var browser = new HttpRequestMessage(HttpMethod.Get, "/v1/snapshot");
            browser.Headers.Add("Origin", "https://example.invalid");
            using var deniedOrigin = await client.SendAsync(browser, deadline.Token);
            Assert.Equal(HttpStatusCode.Forbidden, deniedOrigin.StatusCode);

            using var foreignHost = new HttpRequestMessage(HttpMethod.Get, "/v1/snapshot");
            foreignHost.Headers.Host = "example.invalid:" + new Uri(address).Port;
            using var deniedHost = await client.SendAsync(foreignHost, deadline.Token);
            Assert.Equal(HttpStatusCode.Forbidden, deniedHost.StatusCode);

            using var unavailable = await client.GetAsync("/v1/snapshot", deadline.Token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);

            var scan = monitor.RunAsync(deadline.Token);
            try
            {
                using var response = await client.GetAsync("/v1/events", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
                Assert.True(response.Headers.CacheControl?.NoStore);
                using var body = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
                Assert.Equal("event: snapshot", await body.ReadLineAsync(deadline.Token));
                var first = Assert.IsType<string>(await body.ReadLineAsync(deadline.Token));
                Assert.Contains("Game", first);
                Assert.DoesNotContain("Private", first);
                Assert.Equal(string.Empty, await body.ReadLineAsync(deadline.Token));

                using var snapshot = await client.GetAsync("/v1/snapshot", deadline.Token);
                snapshot.EnsureSuccessStatusCode();
                using var data = JsonDocument.Parse(await snapshot.Content.ReadAsStringAsync(deadline.Token));
                Assert.Equal("Game", data.RootElement.GetProperty("apps")[0].GetProperty("category").GetString());

                Volatile.Write(ref images, [new ProcessImage("krita.exe", null, default)]);
                Assert.Equal("event: change", await body.ReadLineAsync(deadline.Token));
                var changed = Assert.IsType<string>(await body.ReadLineAsync(deadline.Token));
                Assert.Contains("Started", changed);
                Assert.Contains("Stopped", changed);
                Assert.Contains("Tool.Drawing", changed);
            }
            finally
            {
                await deadline.CancelAsync();
                await scan;
            }
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ObsActivityRouteIsOptInAuthenticatedAndCached()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var monitor = new AppMonitor(_ => [], interval: TimeSpan.FromMilliseconds(100));
        var time = new ManualTime();
        var reads = 0;
        using var obs = new ObsActivityCache(_ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult(new ObsStatus(ActivityState.Active, ActivityState.Inactive, ActivityState.Unknown,
                ActivityState.Unsupported));
        }, TimeSpan.FromSeconds(1), time);

        await using var app = LocalApi.Create(new ApiSettings(0, token), monitor, obs);
        await using var plain = LocalApi.Create(new ApiSettings(0, token), monitor);
        await app.StartAsync(deadline.Token);
        await plain.StartAsync(deadline.Token);
        try
        {
            using var client = Client(Assert.Single(app.Urls));
            using var noAuth = await client.GetAsync("/v1/activity/obs", deadline.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);
            Assert.Equal(0, reads);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using (var first = await client.GetAsync("/v1/activity/obs", deadline.Token))
            {
                first.EnsureSuccessStatusCode();
                Assert.True(first.Headers.CacheControl?.NoStore);
                using var data = JsonDocument.Parse(await first.Content.ReadAsStringAsync(deadline.Token));
                var root = data.RootElement;
                Assert.Equal("Active", root.GetProperty("recording").GetString());
                Assert.Equal("Inactive", root.GetProperty("recordingPaused").GetString());
                Assert.Equal("Unknown", root.GetProperty("streaming").GetString());
                Assert.Equal("Unsupported", root.GetProperty("sourceActive").GetString());
                Assert.Equal(time.Now, root.GetProperty("observedAtUtc").GetDateTimeOffset());
            }

            using (var again = await client.GetAsync("/v1/activity/obs", deadline.Token)) again.EnsureSuccessStatusCode();
            Assert.Equal(1, reads);
            time.Now += TimeSpan.FromSeconds(2);
            using (var later = await client.GetAsync("/v1/activity/obs", deadline.Token)) later.EnsureSuccessStatusCode();
            Assert.Equal(2, reads);

            using var other = Client(Assert.Single(plain.Urls));
            other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var disabled = await other.GetAsync("/v1/activity/obs", deadline.Token);
            Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await plain.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ObsActivityCacheSharesOneReadBetweenConcurrentRequests()
    {
        var release = new TaskCompletionSource<ObsStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        using var obs = new ObsActivityCache(_ =>
        {
            Interlocked.Increment(ref reads);
            return release.Task;
        }, TimeSpan.FromSeconds(1), new ManualTime());

        var requests = Enumerable.Range(0, 5).Select(_ => obs.ReadAsync(CancellationToken.None)).ToArray();
        release.SetResult(new ObsStatus(ActivityState.Inactive, ActivityState.Inactive, ActivityState.Active,
            ActivityState.Unsupported));
        var results = await Task.WhenAll(requests);

        Assert.Equal(1, reads);
        Assert.All(results, result => Assert.Equal(ActivityState.Active, result.Streaming));
    }

    [Fact]
    public void ObsConfigurationIsOptInAndLoopbackOnly()
    {
        static Func<string, string?> Env(params (string Name, string Value)[] values) =>
            name => values.FirstOrDefault(v => v.Name == name).Value;

        Assert.Null(ApiSettings.LoadObs(Env()));
        Assert.Null(ApiSettings.LoadObs(Env(("WAC_OBS_ENABLED", "0"))));
        Assert.NotNull(ApiSettings.LoadObs(Env(("WAC_OBS_ENABLED", "1"))));
        Assert.NotNull(ApiSettings.LoadObs(Env(("WAC_OBS_ENABLED", "1"), ("WAC_OBS_ENDPOINT", "ws://[::1]:4460"),
            ("WAC_OBS_PASSWORD", "test-password"), ("WAC_OBS_SOURCE", "Demo Source"))));
        Assert.Throws<ArgumentException>(() => ApiSettings.LoadObs(Env(("WAC_OBS_ENABLED", "yes"))));
        Assert.Throws<ArgumentException>(() => ApiSettings.LoadObs(Env(("WAC_OBS_ENABLED", "1"),
            ("WAC_OBS_ENDPOINT", "ws://192.0.2.5:4455"))));
        Assert.Throws<ArgumentException>(() => ApiSettings.LoadObs(Env(("WAC_OBS_ENABLED", "1"),
            ("WAC_OBS_ENDPOINT", "not a uri"))));
    }

    private static HttpClient Client(string address) =>
        new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri(address) };

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
