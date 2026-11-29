using System.Text.Json;

namespace WindowsAppClassifier;

public sealed partial class AppRules
{
    private const int MaxGitHubCatalogBytes = 2 * 1024 * 1024;
    private static readonly Uri GitHubCatalogUri =
        new("https://raw.githubusercontent.com/i218/WindowsAppClassifier/main/catalog/manual-rules.json");

    private static readonly HttpClient GitHubCatalogClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    });

    /// <summary>Fetches the public executable catalog once and returns a rule set that includes it.</summary>
    /// <param name="cancellationToken">Cancels the request and parsing.</param>
    /// <returns>Rules with the downloaded catalog, or null if it is unavailable or invalid.</returns>
    /// <remarks>
    /// The result retains custom rules and combines the bundled package rules with the downloaded catalog.
    /// The request contains no process data. The catalog is retained in memory for the lifetime of the rule set.
    /// Calling this method explicitly enables a request to GitHub in the Online edition.
    /// </remarks>
    public Task<AppRules?> TryWithGitHubCatalogAsync(CancellationToken cancellationToken = default) =>
        TryWithGitHubCatalogAsync(GitHubCatalogClient, cancellationToken);

    internal async Task<AppRules?> TryWithGitHubCatalogAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await client.GetAsync(
                GitHubCatalogUri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK ||
                response.Content.Headers.ContentLength > MaxGitHubCatalogBytes)
            {
                return null;
            }

            using var body = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var json = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int length;
            while ((length = await body.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) != 0)
            {
                if (json.Length + length > MaxGitHubCatalogBytes)
                {
                    return null;
                }

                json.Write(buffer, 0, length);
            }

            json.Position = 0;
            var downloaded = ReadCatalogRules(json);
            deadline.Token.ThrowIfCancellationRequested();
            var executables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (downloaded.IsEmpty || downloaded.Any(rule =>
                rule.Executable is null || !executables.Add(rule.Executable.Trim())))
            {
                return null;
            }

            return new AppRules(_rules, new ImportedCatalog(BundledPackageRules.Value.AddRange(downloaded)));
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or JsonException or ArgumentException or OperationCanceledException)
        {
            return null;
        }
    }
}
