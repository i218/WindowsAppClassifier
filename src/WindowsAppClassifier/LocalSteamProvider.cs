using System.Globalization;
using System.Security;
using System.Text;
using Microsoft.Win32;

namespace WindowsAppClassifier;

internal sealed class LocalSteamProvider
{
    private const int TextSizeLimit = 4 * 1024 * 1024;
    private const int CacheSizeLimit = 128 * 1024 * 1024;
    private static readonly TimeSpan CatalogRefreshInterval = TimeSpan.FromMinutes(1);

    private readonly Func<string?> _findRoot;
    private readonly TimeProvider _time;
    private SteamCatalog? _catalog;
    private long _lastRefresh;

    internal LocalSteamProvider() : this(FindSteamRoot, TimeProvider.System)
    {
    }

    internal LocalSteamProvider(Func<string?> findRoot, TimeProvider time)
    {
        _findRoot = findRoot;
        _time = time;
    }

    internal SteamCatalog GetCatalog(CancellationToken cancellationToken)
    {
        var now = _time.GetTimestamp();
        if (_catalog is not null && _time.GetElapsedTime(_lastRefresh, now) < CatalogRefreshInterval)
        {
            return _catalog;
        }

        var root = TryLocal(() => ValidateDirectory(_findRoot()));
        _catalog = root is null ? SteamCatalog.Empty : ReadCatalog(root, cancellationToken);
        _lastRefresh = now;
        return _catalog;
    }

    private static SteamCatalog ReadCatalog(string root, CancellationToken cancellationToken)
    {
        var installs = new List<SteamInstallation>();
        foreach (var library in GetLibraries(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var steamApps = TryLocal(() => ValidateDirectory(Path.Combine(library, "steamapps")));
            var common = steamApps is null ? null : TryLocal(() => ValidateDirectory(Path.Combine(steamApps, "common")));
            if (steamApps is null || common is null)
            {
                continue;
            }

            var files = TryLocal(() => Directory.GetFiles(steamApps, "appmanifest_*.acf")) ?? [];
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryLocal(() => ReadManifest(file, common)) is { } installation)
                {
                    installs.Add(installation);
                }
            }
        }

        var ids = installs.Select(app => app.AppId).ToHashSet();
        return ids.Count == 0 ? SteamCatalog.Empty
            : new SteamCatalog(installs, ReadMetadata(root, ids, cancellationToken));
    }

    private static IReadOnlySet<string> GetLibraries(string root)
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
        var paths = TryLocal(() => ReadText(Path.Combine(root, "steamapps", "libraryfolders.vdf")))
            ?.Section("libraryfolders");
        if (paths is null)
        {
            return libraries;
        }

        foreach (var pair in paths)
        {
            if (!uint.TryParse(pair.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            var path = (pair.Value as SteamKeyValues)?.Text("path") ?? pair.Value as string;
            if (TryLocal(() => ValidateDirectory(path)) is { } library)
            {
                libraries.Add(library);
            }
        }
        return libraries;
    }

    private static SteamInstallation? ReadManifest(string file, string common)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        const string prefix = "appmanifest_";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !SteamKeyValues.TryId(name[prefix.Length..], out var id))
        {
            return null;
        }

        var manifest = ReadText(file).Section("AppState");
        if (!SteamKeyValues.TryId(manifest?.Text("appid"), out var manifestId) || id != manifestId
            || manifest?.Text("installdir") is not { Length: > 0 } folder || folder is "." or ".."
            || folder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return null;
        }

        var directory = LocalFiles.Validate(Path.Combine(common, folder), directory: true);
        var title = manifest.Text("name");
        if (string.IsNullOrWhiteSpace(title) || title.Length > 512 || title.Any(char.IsControl))
        {
            title = id.ToString(CultureInfo.InvariantCulture);
        }
        return new SteamInstallation(directory, id, title);
    }

    private static Dictionary<uint, SteamMetadata> ReadMetadata(string root, HashSet<uint> ids, CancellationToken token)
    {
        var cache = Path.Combine(root, "appcache");
        var result = TryLocal(() => SteamAppInfoCache.Read(
            ReadBytes(Path.Combine(cache, "appinfo.vdf"), CacheSizeLimit), ids, token)) ?? [];

        var shards = TryLocal(() => ValidateDirectory(Path.Combine(cache, "appinfo")));
        if (shards is not null)
        {
            foreach (var shard in ids.GroupBy(SteamAppInfoCache.ShardName))
            {
                token.ThrowIfCancellationRequested();
                var entries = TryLocal(() => SteamAppInfoCache.Read(
                    ReadBytes(Path.Combine(shards, shard.Key), CacheSizeLimit), shard.ToHashSet(), token));
                if (entries is null)
                {
                    continue;
                }
                foreach (var pair in entries)
                {
                    result[pair.Key] = pair.Value;
                }
            }
        }
        return result;
    }

    private static SteamKeyValues ReadText(string file) =>
        SteamKeyValues.ParseText(Encoding.UTF8.GetString(ReadBytes(file, TextSizeLimit)));

    private static byte[] ReadBytes(string file, int maximumBytes)
    {
        var path = LocalFiles.Validate(file, directory: false);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > maximumBytes)
        {
            throw new InvalidDataException("Steam cache file exceeds the size limit.");
        }

        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static string? ValidateDirectory(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : LocalFiles.Validate(path.Replace('/', '\\'), directory: true);

    internal static T? TryLocal<T>(Func<T?> action) where T : class
    {
        try
        {
            return action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                                  or SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? FindSteamRoot()
    {
        var user = TryLocal(() => ReadSteamPath(RegistryHive.CurrentUser, RegistryView.Default, "SteamPath"));
        if (user is not null)
        {
            return user;
        }

        return TryLocal(() => ReadSteamPath(RegistryHive.LocalMachine, RegistryView.Registry32, "InstallPath"))
            ?? TryLocal(() => ReadSteamPath(RegistryHive.LocalMachine, RegistryView.Registry64, "InstallPath"));
    }

    private static string? ReadSteamPath(RegistryHive hive, RegistryView view, string property)
    {
        using var registry = RegistryKey.OpenBaseKey(hive, view);
        using var steam = registry.OpenSubKey(@"Software\Valve\Steam", writable: false);
        var candidate = ValidateDirectory(steam?.GetValue(property, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string);
        if (candidate is not null)
        {
            LocalFiles.Validate(Path.Combine(candidate, "steam.exe"), directory: false);
        }
        return candidate;
    }
}

internal sealed record SteamInstallation(string Directory, uint AppId, string Name);

internal sealed class SteamCatalog
{
    internal static readonly SteamCatalog Empty = new([], new Dictionary<uint, SteamMetadata>());

    private readonly (string Prefix, SteamAppInfo? App)[] _byDirectory;

    internal SteamCatalog(IEnumerable<SteamInstallation> installs, IReadOnlyDictionary<uint, SteamMetadata> metadata)
    {
        _byDirectory = installs.GroupBy(install => install.Directory, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Prefix: group.Key + Path.DirectorySeparatorChar,
                App: group.Select(install => install.AppId).Distinct().Take(2).Count() == 1
                    ? Describe(group.First(), metadata) : null))
            .OrderByDescending(entry => entry.Prefix.Length)
            .ToArray();
    }

    internal SteamAppInfo? Find(string? executablePath)
    {
        if (_byDirectory.Length == 0 || executablePath is null || !Path.IsPathFullyQualified(executablePath))
        {
            return null;
        }

        var path = LocalSteamProvider.TryLocal(() => Path.GetFullPath(executablePath));
        if (path is null)
        {
            return null;
        }

        foreach (var (prefix, app) in _byDirectory)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return app is not null && LocalSteamProvider.TryLocal(() => LocalFiles.Validate(path, directory: false)) is not null
                    ? app : null;
            }
        }
        return null;
    }

    private static SteamAppInfo Describe(SteamInstallation install, IReadOnlyDictionary<uint, SteamMetadata> metadata) =>
        metadata.TryGetValue(install.AppId, out var info)
            ? new SteamAppInfo(install.AppId, install.Name, info.Type, info.Genres, info.Tags)
            : new SteamAppInfo(install.AppId, install.Name, null, [], []);
}
