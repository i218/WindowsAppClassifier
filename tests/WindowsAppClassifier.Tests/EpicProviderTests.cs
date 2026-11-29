using System.Text.Json;
using System.Text.Json.Nodes;

namespace WindowsAppClassifier.Tests;

public sealed class EpicProviderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("WacEpicTests-");
    private string Manifests => Path.Combine(_root.FullName, "EpicGamesLauncher", "Data", "Manifests");

    [Fact]
    public void MatchesLaunchAndNamedGameProcessWithoutClassifyingHelpersAsGames()
    {
        var dir = CreateInstall("game");
        var main = CreateFile(dir, "Binaries", "TestGame.exe");
        var helper = CreateFile(dir, "helper.exe");
        var other = CreateFile(CreateInstall("game-other"), "TestGame.exe");
        var manifest = Manifest(dir);
        manifest["MainWindowProcessName"] = "testgame.exe";
        WriteManifest("game", manifest);
        var catalog = ReadCatalog();

        var game = Assert.IsType<EpicAppInfo>(catalog.Find(main));
        Assert.Equal(new EpicAppInfo("sample-namespace", "sample-item", "sample-app", "Sample Game", true), game);
        Assert.True(catalog.Find(Path.Combine(dir, "BOOTSTRAP.EXE"))?.IsGame);
        Assert.Equal(game with { IsGame = false }, catalog.Find(helper));
        Assert.Null(catalog.Find(other));
        Assert.Null(catalog.Find("TestGame.exe"));
        Assert.Null(catalog.Find(null));
    }

    [Theory]
    [InlineData("applications", true, true, false, null)]
    [InlineData("games,addons/launchable", true, true, false, null)]
    [InlineData("games,plugins/engine", true, true, false, null)]
    [InlineData("games", false, true, false, null)]
    [InlineData("games", true, false, false, null)]
    [InlineData("games", true, true, null, null)]
    [InlineData("games", true, true, false, "other-base-game")]
    public void RequiresPositiveGameEvidence(string categories, bool app, bool exe, bool? incomplete, string? parent)
    {
        var dir = CreateInstall("tool");
        var manifest = Manifest(dir);
        manifest["AppCategories"] = JsonSerializer.SerializeToNode(categories.Split(','));
        manifest["bIsApplication"] = app;
        manifest["bIsExecutable"] = exe;
        manifest["bIsIncompleteInstall"] = JsonSerializer.SerializeToNode(incomplete);
        manifest["MainGameAppName"] = parent;
        WriteManifest("tool", manifest);
        var launch = Path.Combine(dir, "bootstrap.exe");
        var info = Assert.IsType<EpicAppInfo>(ReadCatalog().Find(launch));

        Assert.False(info.IsGame);
        Assert.Equal(AppCategories.Unknown, new AppRules().Classify(new("bootstrap.exe", launch, default), epic: info).Category);
    }

    [Fact]
    public void IndexedLocationRequiresTheCompleteIdentity()
    {
        var moved = CreateInstall("moved");
        WriteManifest("stale", Manifest(Path.Combine(_root.FullName, "missing")));
        var path = Path.Combine(_root.FullName, "UnrealEngineLauncher", "LauncherInstalled.dat");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        void WriteIndex(string itemId) => File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            InstallationList = new[]
            {
                new { NamespaceId = "sample-namespace", ItemId = itemId, AppName = "sample-app", InstallLocation = moved }
            }
        }));
        var launch = Path.Combine(moved, "bootstrap.exe");

        WriteIndex("other-item");
        Assert.Null(ReadCatalog().Find(launch));
        WriteIndex("sample-item");
        Assert.True(ReadCatalog().Find(launch)?.IsGame);
    }

    [Fact]
    public void SkipsIncompleteBrokenAndUnsafeManifests()
    {
        var dir = CreateInstall("invalid");
        var manifest = Manifest(dir);
        manifest["bIsIncompleteInstall"] = true;
        WriteManifest("unfinished", manifest);
        manifest["bIsIncompleteInstall"] = false;
        manifest["LaunchExecutable"] = "../invalid/bootstrap.exe";
        WriteManifest("traversal", manifest);
        manifest["LaunchExecutable"] = Path.Combine(dir, "bootstrap.exe");
        WriteManifest("rooted", manifest);
        manifest["LaunchExecutable"] = "bootstrap.exe";
        manifest["InstallLocation"] = @"\\example.invalid\share\game";
        WriteManifest("remote", manifest);
        File.WriteAllText(Path.Combine(Manifests, "broken.item"), "{");

        var valid = CreateInstall("valid");
        WriteManifest("valid", Manifest(valid));
        var catalog = ReadCatalog();
        Assert.Null(catalog.Find(Path.Combine(dir, "bootstrap.exe")));
        Assert.True(catalog.Find(Path.Combine(valid, "bootstrap.exe"))?.IsGame);
    }

    [Fact]
    public void SharedDirectoryRequiresAnUnambiguousExactExecutable()
    {
        var dir = CreateInstall("shared");
        WriteManifest("first", Manifest(dir));
        var second = Manifest(dir);
        second["CatalogItemId"] = "another-item";
        second["LaunchExecutable"] = "another.exe";
        var launch = CreateFile(dir, "another.exe");
        var helper = CreateFile(dir, "helper.exe");
        WriteManifest("second", second);
        var catalog = ReadCatalog();

        Assert.Equal("another-item", catalog.Find(launch)?.CatalogItemId);
        Assert.Null(catalog.Find(helper));
        second["LaunchExecutable"] = "bootstrap.exe";
        WriteManifest("second", second);
        Assert.Null(ReadCatalog().Find(Path.Combine(dir, "bootstrap.exe")));
    }

    [Fact]
    public async Task MonitorPublishesEpicMetadataWithoutPathsAndPreservesExplicitRules()
    {
        var dir = CreateInstall("game");
        WriteManifest("game", Manifest(dir));
        var launch = Path.Combine(dir, "bootstrap.exe");
        var image = new ProcessImage("bootstrap.exe", launch, default);
        var helperPath = CreateFile(dir, "helper.exe");
        var helper = new ProcessImage("helper.exe", helperPath, default);
        var epic = new LocalEpicProvider(_root.FullName, TimeProvider.System);
        var monitor = new AppMonitor(_ => [image, helper], epic: epic);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var scan = monitor.RunAsync(timeout.Token);
        try
        {
            await using var events = monitor.WatchAsync(timeout.Token).GetAsyncEnumerator();
            Assert.True(await events.MoveNextAsync());
            var snapshot = events.Current.Snapshot;
            var game = Assert.Single(snapshot.Apps, app => app.Category == AppCategories.Game);
            Assert.Equal("Sample Game", game.DisplayName);
            Assert.True(game.Epic?.IsGame);
            Assert.False(Assert.Single(snapshot.Apps, app => app.Category == AppCategories.Unknown).Epic?.IsGame);
            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Contains("\"catalogItemId\":\"sample-item\"", json);
            Assert.DoesNotContain("installLocation", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(_root.Name, json);
            Assert.False(monitor.DiagnosticWriteFailed);

            var rules = new AppRules([new AppRule(AppCategories.Coding, Executable: "bootstrap.exe")]);
            Assert.Equal(AppCategories.Coding, rules.Classify(image, epic: game.Epic).Category);
            var steam = new SteamAppInfo(400040, "ShareX", "Application", [], []);
            Assert.Equal(AppCategories.Capture, new AppRules().Classify(image, steam, game.Epic).Category);
        }
        finally
        {
            await timeout.CancelAsync();
            await scan;
        }
    }

    private EpicCatalog ReadCatalog() =>
        new LocalEpicProvider(_root.FullName, TimeProvider.System).GetCatalog(CancellationToken.None);

    private string CreateInstall(string name)
    {
        var dir = Path.Combine(_root.FullName, name);
        CreateFile(dir, "bootstrap.exe");
        return dir;
    }

    private static string CreateFile(string directory, params string[] relative)
    {
        var path = Path.Combine(directory, Path.Combine(relative));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return path;
    }

    private static JsonObject Manifest(string directory) => new()
    {
        ["CatalogNamespace"] = "sample-namespace",
        ["CatalogItemId"] = "sample-item",
        ["AppName"] = "sample-app",
        ["DisplayName"] = "Sample Game",
        ["AppCategories"] = new JsonArray("public", "games", "applications"),
        ["bIsApplication"] = true,
        ["bIsExecutable"] = true,
        ["bIsIncompleteInstall"] = false,
        ["InstallLocation"] = directory.Replace('\\', '/'),
        ["LaunchExecutable"] = "bootstrap.exe"
    };

    private void WriteManifest(string name, JsonObject manifest)
    {
        Directory.CreateDirectory(Manifests);
        var path = Path.Combine(Manifests, name + ".item");
        File.WriteAllText(path, manifest.ToJsonString());
    }

    public void Dispose() => _root.Delete(recursive: true);
}
