#if WAC_ONLINE_CATALOG
using System.Net;

namespace WindowsAppClassifier.Tests;

public sealed class GitHubCatalogTests
{
    [Fact]
    public async Task LoadAddsExactRulesWithoutSendingProcessData()
    {
        using var handler = new CatalogHandler(HttpStatusCode.OK, """
            [{"category":"Game","displayName":"Example Game","executable":"example-game.exe"},
             {"category":"Game","executable":"preferred.exe"}]
            """);
        using var client = new HttpClient(handler);
        var rules = new AppRules([new(AppCategories.Drawing, Executable: "preferred.exe")]);

        var loaded = await rules.TryWithGitHubCatalogAsync(client, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(("Example Game", AppCategories.Game), loaded.Classify(new("EXAMPLE-GAME.EXE", null, default)));
        Assert.Equal(AppCategories.Drawing, loaded.Classify(new("preferred.exe", null, default)).Category);
        Assert.Equal(AppCategories.Communication, loaded.Classify(
            new("telegram.exe", null, new("Telegram Desktop", "Telegram FZ-LLC", null))).Category);
        Assert.Equal(AppCategories.Unknown, rules.Classify(new("example-game.exe", null, default)).Category);
        Assert.Equal(1, handler.RequestCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.Redirect, "")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, """[{"category":"Game","executable":"folder/game.exe"}]""")]
    [InlineData(HttpStatusCode.OK, """[{"category":"Game","executable":"game.exe"},{"category":"Game","executable":"GAME.EXE"}]""")]
    public async Task UnavailableOrInvalidCatalogLeavesOriginalRulesUsable(HttpStatusCode status, string content)
    {
        using var client = new HttpClient(new CatalogHandler(status, content));
        var rules = new AppRules();
        Assert.Null(await rules.TryWithGitHubCatalogAsync(client, CancellationToken.None));
        Assert.Equal(AppCategories.Drawing, rules.Classify(new("krita.exe", null, default)).Category);
    }

    [Fact]
    public async Task OversizedResponseIsRejected()
    {
        using var client = new HttpClient(new CatalogHandler(HttpStatusCode.OK, new string(' ', 2 * 1024 * 1024 + 1)));
        Assert.Null(await new AppRules().TryWithGitHubCatalogAsync(client, CancellationToken.None));
    }

    [Fact]
    public async Task CancellationIsPropagated()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var client = new HttpClient(new CatalogHandler(HttpStatusCode.OK, ""));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AppRules().TryWithGitHubCatalogAsync(client, cancellation.Token));
    }

    private sealed class CatalogHandler(HttpStatusCode status, string content) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestCount++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://raw.githubusercontent.com/i218/WindowsAppClassifier/main/catalog/manual-rules.json",
                request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Content);
            Assert.Empty(request.Headers);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(content) });
        }
    }
}
#endif
