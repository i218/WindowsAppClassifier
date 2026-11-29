using System.Text.Json;
using static WindowsAppClassifier.LocalFiles;

namespace WindowsAppClassifier;

internal sealed class LocalEpicProvider(string dataRoot, TimeProvider time)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private EpicCatalog? _catalog;
    private long _lastRefresh;

    internal LocalEpicProvider() : this(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic"),
        TimeProvider.System)
    {
    }

    internal EpicCatalog GetCatalog(CancellationToken token)
    {
        var now = time.GetTimestamp();
        if (_catalog is not null && time.GetElapsedTime(_lastRefresh, now) < RefreshInterval)
        {
            return _catalog;
        }

        _catalog = ReadCatalog(token);
        _lastRefresh = now;
        return _catalog;
    }

    private EpicCatalog ReadCatalog(CancellationToken token)
    {
        var manifests = TryLocal(() => Validate(Path.Combine(dataRoot, "EpicGamesLauncher", "Data", "Manifests"), true));
        var files = manifests is null ? [] : TryLocal(() => Directory.GetFiles(manifests, "*.item")) ?? [];
        if (files.Length == 0)
        {
            return new EpicCatalog([]);
        }

        var index = ReadJson<InstallIndex>(Path.Combine(dataRoot, "UnrealEngineLauncher", "LauncherInstalled.dat"), 4 << 20);
        var installs = new List<EpicInstallation>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var manifest = ReadJson<Manifest>(file, 1 << 20);
            if (manifest is not null && ReadInstallation(manifest, index) is { } install)
            {
                installs.Add(install);
            }
        }
        return new EpicCatalog(installs);
    }

    private static EpicInstallation? ReadInstallation(Manifest manifest, InstallIndex? index)
    {
        if (!IsIdentifier(manifest.CatalogNamespace) || !IsIdentifier(manifest.CatalogItemId)
            || !IsIdentifier(manifest.AppName) || manifest.BIsIncompleteInstall is true
            || !IsRelativeExecutable(manifest.LaunchExecutable))
        {
            return null;
        }

        var location = ResolveLaunch(manifest.InstallLocation, manifest.LaunchExecutable!);
        if (location is null && index?.InstallationList is { } entries)
        {
            var alternatives = entries.OfType<IndexEntry>()
                .Where(entry => entry.NamespaceId == manifest.CatalogNamespace && entry.ItemId == manifest.CatalogItemId
                    && entry.AppName == manifest.AppName)
                .Select(entry => entry.InstallLocation)
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            if (alternatives.Length == 1)
            {
                location = ResolveLaunch(alternatives[0], manifest.LaunchExecutable!);
            }
        }

        if (location is null)
        {
            return null;
        }

        var title = manifest.DisplayName;
        if (string.IsNullOrWhiteSpace(title) || title.Length > 512 || title.Any(char.IsControl))
        {
            title = manifest.AppName!;
        }

        var categories = (manifest.AppCategories ?? []).OfType<string>();
        var isGame = manifest.BIsIncompleteInstall is false && manifest.BIsApplication is true
            && manifest.BIsExecutable is true && categories.Contains("games", StringComparer.OrdinalIgnoreCase)
            && !manifest.AppName!.StartsWith("UE_", StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(manifest.MainGameAppName)
                || string.Equals(manifest.MainGameAppName, manifest.AppName, StringComparison.OrdinalIgnoreCase))
            && !categories.Concat((manifest.TechnicalType ?? "").Split(',')).Any(IsNonGameCategory);
        var info = new EpicAppInfo(manifest.CatalogNamespace!, manifest.CatalogItemId!, manifest.AppName!, title, isGame);
        var mainProcess = manifest.MainWindowProcessName;
        if (!IsRelativeExecutable(mainProcess) || mainProcess!.IndexOfAny(['/', '\\']) >= 0)
        {
            mainProcess = null;
        }

        return new EpicInstallation(location.Directory, location.Executable, mainProcess, info);
    }

    private static bool IsNonGameCategory(string category) =>
        category.Split('/', 2)[0].Trim().ToLowerInvariant() is
            "addons" or "plugins" or "editors" or "demos" or "digitalextras" or "engines" or "software";

    private static bool IsIdentifier(string? value) => value is { Length: > 0 and <= 256 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool IsRelativeExecutable(string? path) =>
        path is { Length: > 0 and <= 1024 } && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && !Path.IsPathRooted(path) && !path.Contains(':') && !path.Any(char.IsControl)
        && path.Split(['/', '\\']).All(segment => segment is not ("" or "." or ".."));

    private static LaunchLocation? ResolveLaunch(string? root, string relative) => TryLocal(() =>
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        var dir = Validate(root.Replace('/', '\\'), directory: true);
        if (dir == Path.GetPathRoot(dir))
        {
            return null;
        }

        return new LaunchLocation(dir, Validate(Path.Combine(dir, relative.Replace('/', '\\')), directory: false));
    });

    private static T? ReadJson<T>(string path, int limit) where T : class => TryLocal(() =>
    {
        using var input = new FileStream(Validate(path, directory: false), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > limit)
        {
            return null;
        }
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        try
        {
            var json = bytes.AsSpan();
            return JsonSerializer.Deserialize<T>(json.StartsWith("\uFEFF"u8) ? json[3..] : json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    });

    private sealed record LaunchLocation(string Directory, string Executable);
    private sealed record InstallIndex(IndexEntry?[]? InstallationList);
    private sealed record IndexEntry(string? NamespaceId, string? ItemId, string? AppName, string? InstallLocation);
    private sealed record Manifest(string? CatalogNamespace, string? CatalogItemId, string? AppName,
        string? DisplayName, string? InstallLocation, string? LaunchExecutable, string? MainWindowProcessName,
        string? MainGameAppName, string?[]? AppCategories, string? TechnicalType, bool? BIsApplication,
        bool? BIsExecutable, bool? BIsIncompleteInstall);
}

internal sealed record EpicInstallation(string Directory, string LaunchExecutable, string? MainProcess, EpicAppInfo App);

internal sealed class EpicCatalog(IEnumerable<EpicInstallation> installs)
{
    private readonly IGrouping<string, EpicInstallation>[] _directories = installs.Distinct()
        .GroupBy(install => install.Directory + Path.DirectorySeparatorChar, StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(group => group.Key.Length).ToArray();

    internal EpicAppInfo? Find(string? executablePath)
    {
        if (executablePath is null || !Path.IsPathFullyQualified(executablePath) || _directories.Length == 0
            || TryLocal(() => Path.GetFullPath(executablePath)) is not { } path)
        {
            return null;
        }

        var matches = _directories.FirstOrDefault(group => path.StartsWith(group.Key, StringComparison.OrdinalIgnoreCase));
        if (matches is null || TryLocal(() => Validate(path, directory: false)) is null)
        {
            return null;
        }

        var exact = matches.Where(install => Same(install.LaunchExecutable, path)).Take(2).ToArray();
        if (exact.Length != 0)
        {
            return exact.Length == 1 ? exact[0].App : null;
        }

        if (matches.Take(2).Count() != 1)
        {
            return null;
        }

        var candidate = matches.First();
        return candidate.App with { IsGame = candidate.App.IsGame && Same(candidate.MainProcess, Path.GetFileName(path)) };
    }

    private static bool Same(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
