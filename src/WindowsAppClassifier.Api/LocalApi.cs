using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace WindowsAppClassifier.Api;

internal sealed record ApiSettings(int Port, string Token)
{
    internal static ApiSettings Load()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("WAC_API_PORT"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw new ArgumentException("Set an explicit local API port.");
        }

        var token = Environment.GetEnvironmentVariable("WAC_API_TOKEN");
        if (token is null || token.Length != 64 || !token.All(char.IsAsciiHexDigit))
        {
            throw new ArgumentException("Set a 32-byte hex API token.");
        }

        return new ApiSettings(port, token);
    }

    internal static EncryptedDiagnostics? LoadDiagnostics(Func<string, string?> readEnvironment)
    {
        var enabled = readEnvironment("WAC_DIAGNOSTICS_ENABLED");
        if (enabled == "0")
        {
            return null;
        }
        if (enabled is not (null or "1"))
        {
            throw new ArgumentException("WAC_DIAGNOSTICS_ENABLED must be 0 or 1.");
        }

        var directory = readEnvironment("WAC_DIAGNOSTICS_DIR");
        var publicKey = readEnvironment("WAC_DIAGNOSTICS_PUBLIC_KEY_PEM");
        if (enabled is null && directory is null && publicKey is null)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(publicKey))
        {
            throw new ArgumentException("Diagnostics require a local directory and the recipient's public key.");
        }

        return new EncryptedDiagnostics(directory, publicKey);
    }

    internal const string DefaultObsEndpoint = "ws://127.0.0.1:4455";

    /// <summary>
    /// The opt-in OBS reader: <c>WAC_OBS_ENABLED=1</c>, optional <c>WAC_OBS_ENDPOINT</c> (a literal loopback
    /// ws URI, <see cref="DefaultObsEndpoint"/> by default), <c>WAC_OBS_PASSWORD</c> and <c>WAC_OBS_SOURCE</c>.
    /// Returns null when OBS is not enabled. Creating the reader does not contact OBS.
    /// </summary>
    internal static ObsStatusReader? LoadObs(Func<string, string?> readEnvironment)
    {
        var enabled = readEnvironment("WAC_OBS_ENABLED");
        if (enabled is null or "0")
        {
            return null;
        }
        if (enabled != "1")
        {
            throw new ArgumentException("WAC_OBS_ENABLED must be 0 or 1.");
        }

        var endpoint = readEnvironment("WAC_OBS_ENDPOINT");
        if (!Uri.TryCreate(string.IsNullOrEmpty(endpoint) ? DefaultObsEndpoint : endpoint, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("WAC_OBS_ENDPOINT must be a ws URI with a literal loopback address.");
        }
        var password = readEnvironment("WAC_OBS_PASSWORD");
        return new ObsStatusReader(uri, string.IsNullOrEmpty(password) ? null : password, readEnvironment("WAC_OBS_SOURCE"));
    }

    public override string ToString() => $"Local API port {Port}";
}

internal static class LocalApi
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<AppChangeKind>(), new JsonStringEnumConverter<ActivityState>() }
    };

    /// <param name="obs">OBS status for <c>GET /v1/activity/obs</c>; null leaves the route unmapped (404).</param>
    internal static WebApplication Create(ApiSettings settings, AppMonitor monitor, ObsActivityCache? obs = null)
    {
        var expectedToken = Encoding.ASCII.GetBytes(settings.Token);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            EnvironmentName = Environments.Production
        });
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.WebHost.UseKestrelCore();
        builder.WebHost.PreferHostingUrls(false);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxRequestHeadersTotalSize = 8 * 1024;
            options.Listen(IPAddress.Loopback, settings.Port, listen => listen.Protocols = HttpProtocols.Http1);
        });

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";

            if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress)
                || context.Request.Host.Host != "127.0.0.1"
                || context.Request.Host.Port != context.Connection.LocalPort
                || context.Request.Headers.ContainsKey("Origin"))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            if (!Authorized(context.Request, expectedToken))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }

            await next(context);
        });

        app.MapGet("/v1/snapshot", () => monitor.Current is { } snapshot
            ? (IResult)Results.Json(snapshot, JsonOptions)
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));

        app.MapGet("/v1/events", async (HttpContext context) =>
        {
            using var streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(
                context.RequestAborted, app.Lifetime.ApplicationStopping);

            context.Response.ContentType = "text/event-stream";
            try
            {
                await context.Response.StartAsync(streamLifetime.Token);
                await foreach (var update in monitor.WatchAsync(streamLifetime.Token))
                {
                    using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(streamLifetime.Token);
                    writeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var name = update.IsInitial ? "snapshot" : "change";
                    var payload = JsonSerializer.Serialize(update, JsonOptions);
                    await context.Response.WriteAsync($"event: {name}\ndata: {payload}\n\n", writeTimeout.Token);
                    await context.Response.Body.FlushAsync(writeTimeout.Token);
                }
            }
            catch (OperationCanceledException) when (streamLifetime.IsCancellationRequested)
            {
            }
            catch (OperationCanceledException)
            {
                context.Abort();
            }
            catch (IOException)
            {
                context.Abort();
            }
        });

        if (obs is not null)
        {
            // A CancellationToken parameter (bound to RequestAborted) keeps this off the RequestDelegate
            // overload, which would drop the returned IResult.
            app.MapGet("/v1/activity/obs", async (CancellationToken cancellationToken) =>
                Results.Json(await obs.ReadAsync(cancellationToken), JsonOptions));
        }
        return app;
    }

    private static bool Authorized(HttpRequest request, ReadOnlySpan<byte> expected)
    {
        var authorization = request.Headers.Authorization;
        const string prefix = "Bearer ";
        if (authorization.Count != 1 || authorization[0] is not { } header
            || header.Length != prefix.Length + expected.Length
            || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Span<byte> supplied = stackalloc byte[64];
        var token = header.AsSpan(prefix.Length);
        for (var i = 0; i < token.Length; i++)
        {
            if (!char.IsAsciiHexDigit(token[i]))
            {
                return false;
            }
            supplied[i] = (byte)token[i];
        }

        return CryptographicOperations.FixedTimeEquals(supplied, expected);
    }
}
