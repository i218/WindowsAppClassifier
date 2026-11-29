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
}
