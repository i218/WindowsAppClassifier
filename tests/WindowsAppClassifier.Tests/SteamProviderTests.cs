using System.Text;

namespace WindowsAppClassifier.Tests;

public sealed class SteamProviderTests : IDisposable
{
    private static readonly string[] CacheKeys = ["appinfo", "common", "type", "genres", "store_tags", "0", "1"];
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("WacSteamTests-");

    [Theory]
    [InlineData(0x07564427u)]
    [InlineData(0x07564428u)]
    [InlineData(0x07564429u)]
    public void MatchesEachInstallationByDirectoryBoundaryAndReadsFlatCache(uint version)
    {
        var first = Install(_temp.FullName, 431960, "Wallpapers", "runtime\\wallpaper64.exe");
        var otherLibrary = Path.Combine(_temp.FullName, "Other");
        var second = Install(otherLibrary, 431960, "Wallpapers", "wallpaper32.exe");
        var adjacent = Install(_temp.FullName, 10, "Wallpapers-old", "other.exe");
        File.WriteAllText(Path.Combine(_temp.FullName, "steamapps", "libraryfolders.vdf"),
            $$"""
            "libraryfolders" { "1" { "path" "{{otherLibrary.Replace("\\", "\\\\")}}" } }
            """);

        WriteFlatCache(version, (431960, "Application"));
        var catalog = Provider().GetCatalog(CancellationToken.None);
        var wallpaper = Assert.IsType<SteamAppInfo>(catalog.Find(first));
        Assert.Equal(431960u, wallpaper.AppId);
        Assert.Equal("Application", wallpaper.Type);
        Assert.Equal<uint>([57u, 4u], wallpaper.GenreIds);
        Assert.Equal<uint>([87u, 4085u], wallpaper.TagIds);
        Assert.Equal(wallpaper, catalog.Find(second));
        Assert.Equal(10u, catalog.Find(adjacent)?.AppId);
        Assert.Null(catalog.Find(Path.Combine(_temp.FullName, "steamapps", "common", "wallpaper64.exe")));
        Assert.Null(catalog.Find("wallpaper64.exe"));
        Assert.Null(catalog.Find(null));
    }

    [Fact]
    public void InvalidCacheDoesNotRemoveTheManifestMatch()
    {
        var path = Install(_temp.FullName, 400040, "ShareX", "ShareX.exe");
        File.WriteAllBytes(CachePath(), [0, 0, 0, 0, 0, 0, 0, 0]);
        var steam = Assert.IsType<SteamAppInfo>(Provider().GetCatalog(CancellationToken.None).Find(path));
        Assert.Equal(400040u, steam.AppId);
        Assert.Null(steam.Type);
        Assert.Empty(steam.GenreIds);
        Assert.Empty(steam.TagIds);
    }

    [Fact]
    public void ReadsVersion42ShardWithIndexAndStringTable()
    {
        const uint id = 400040;
        var path = Install(_temp.FullName, id, "ShareX", "ShareX.exe");
        var directory = Directory.CreateDirectory(Path.Combine(_temp.FullName, "appcache", "appinfo"));
        using (var output = new BinaryWriter(File.Create(Path.Combine(directory.FullName, SteamAppInfoCache.ShardName(id)))))
        {
            var entry = CacheEntry("Application");
            var keys = Encoding.UTF8.GetBytes(string.Join('\0', CacheKeys) + '\0');

            output.Write(0x0756442Au);
            output.Write(1u); // public universe
            output.Write(0x10u); // synthetic shard number
            output.Write(256u);
            output.Write(1u);
            output.Write(19u); // entry header and summary
            output.Write((uint)CacheKeys.Length);
            output.Write((uint)keys.Length);
            output.Write((uint)entry.Length + 20);
            output.Write(0UL); // CRC fields
            output.Write(id);
            output.Write(0u);
            output.Write((uint)entry.Length + 20);
            output.Write(3u);
            output.Write(new byte[3]); // summary
            output.Write(keys);
            output.Write(new byte[20]); // binary digest
            output.Write(entry);
        }

        var steam = Assert.IsType<SteamAppInfo>(Provider().GetCatalog(CancellationToken.None).Find(path));
        Assert.Equal("Application", steam.Type);
        Assert.Equal<uint>([57u, 4u], steam.GenreIds);
        Assert.Equal<uint>([87u, 4085u], steam.TagIds);
    }

    [Fact]
    public async Task MonitorMapsSteamGameAndAppliesConfiguredRulesToOtherTypes()
    {
        var game = Install(_temp.FullName, 11, "Game Example", "engine.exe");
        var tool = Install(_temp.FullName, 12, "Tool Example", "tool.exe");
        var application = Install(_temp.FullName, 13, "App Example", "other.exe");
        WriteFlatCache(0x07564429u, (11, "game"), (12, "Tool"), (13, "Application"));
        using var configured = new MemoryStream("""
            [
              {"category":"Tool.Coding","steamAppId":11},
              {"category":"Tool.Drawing","displayName":"Steam tool","steamType":"tool","steamGenreId":57,"steamTagId":4085}
            ]
            """u8.ToArray());
        var rules = AppRules.FromJson(configured, includeBuiltInRules: false);
        var monitor = new AppMonitor(_ =>
            [new("engine.exe", game, default), new("tool.exe", tool, default), new("other.exe", application, default)],
            rules, steam: Provider());

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var scan = monitor.RunAsync(deadline.Token);
        try
        {
            await using var watch = monitor.WatchAsync(deadline.Token).GetAsyncEnumerator();
            Assert.True(await watch.MoveNextAsync());
            var apps = watch.Current.Snapshot.Apps.ToDictionary(app => app.Steam!.AppId);
            Assert.Equal(("Game Example", AppCategories.Game), (apps[11].DisplayName, apps[11].Category));
            Assert.Equal(("Steam tool", AppCategories.Drawing), (apps[12].DisplayName, apps[12].Category));
            Assert.Equal(("other.exe", AppCategories.Unknown), (apps[13].DisplayName, apps[13].Category));
        }
        finally
        {
            await deadline.CancelAsync();
            await scan;
        }
    }

    [Fact]
    public void AppInfoEqualityIgnoresArrayInstances()
    {
        var first = new SteamAppInfo(400040, "ShareX", "Application", [57], [809, 87]);
        var second = new SteamAppInfo(400040, "ShareX", "Application", [57], [809, 87]);
        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
        Assert.NotEqual(first, second with { TagIds = [809] });
    }

    private LocalSteamProvider Provider() => new(() => _temp.FullName, TimeProvider.System);

    private static string Install(string library, uint id, string folder, string executable)
    {
        var steamApps = Path.Combine(library, "steamapps");
        var fullPath = Path.Combine(steamApps, "common", folder, executable);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(Path.Combine(steamApps, $"appmanifest_{id}.acf"),
            $$""" "AppState" { "appid" "{{id}}" "name" "{{folder}}" "installdir" "{{folder}}" } """);
        File.WriteAllBytes(fullPath, []);
        return fullPath;
    }

    private string CachePath() =>
        Path.Combine(Directory.CreateDirectory(Path.Combine(_temp.FullName, "appcache")).FullName, "appinfo.vdf");

    private void WriteFlatCache(uint version, params (uint AppId, string Type)[] entries)
    {
        using var writer = new BinaryWriter(File.Create(CachePath()));
        var withKeyTable = version == 0x07564429u;
        var entryHeaderLength = version == 0x07564427u ? 40 : 60;
        writer.Write(version);
        writer.Write(1u);
        if (withKeyTable)
        {
            writer.Write(0L);
        }
        foreach (var (id, type) in entries)
        {
            var entry = CacheEntry(type, withKeyTable);
            writer.Write(id);
            writer.Write((uint)(entry.Length + entryHeaderLength));
            writer.Write(new byte[entryHeaderLength]);
            writer.Write(entry);
        }
        writer.Write(0u);
        if (withKeyTable)
        {
            var tableOffset = writer.BaseStream.Position;
            writer.Write((uint)CacheKeys.Length);
            writer.Write(Encoding.UTF8.GetBytes(string.Join('\0', CacheKeys) + '\0'));
            writer.BaseStream.Position = 8;
            writer.Write(tableOffset);
        }
    }

    private static byte[] CacheEntry(string type, bool withKeyTable = true)
    {
        using var memory = new MemoryStream();
        using var writer = new BinaryWriter(memory);
        WriteKey(0, "appinfo");
        WriteKey(0, "common");
        WriteKey(1, "type");
        writer.Write(Encoding.UTF8.GetBytes(type + '\0'));
        WriteKey(0, "genres");
        WriteKey(2, "0");
        writer.Write(57u);
        WriteKey(2, "1");
        writer.Write(4u);
        writer.Write((byte)8);
        WriteKey(0, "store_tags");
        WriteKey(2, "0");
        writer.Write(87u);
        WriteKey(1, "1");
        writer.Write("4085\0"u8);
        writer.Write(new byte[] { 8, 8, 8, 8 });
        return memory.ToArray();

        void WriteKey(byte kind, string name)
        {
            writer.Write(kind);
            if (withKeyTable)
            {
                writer.Write(Array.IndexOf(CacheKeys, name));
            }
            else
            {
                writer.Write(Encoding.UTF8.GetBytes(name + '\0'));
            }
        }
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
