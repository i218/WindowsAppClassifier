using System.Collections.Immutable;
using System.Text.Json;

namespace WindowsAppClassifier;

public static class AppCategories
{
    public const string Game = "Game";
    public const string GameEmulation = "Tool.GameEmulation";
    public const string GamingUtility = "Tool.Gaming";
    public const string Drawing = "Tool.Drawing";
    public const string Coding = "Tool.Coding";
    public const string Capture = "Tool.Capture";
    public const string Customization = "Tool.Customization";
    public const string Browser = "Browser";
    public const string Communication = "Communication";
    public const string Media = "Media";
    public const string Productivity = "Productivity";
    public const string System = "System";
    public const string Unknown = "Unknown";
}

public sealed record AppRule(
    string Category,
    string? DisplayName = null,
    string? Executable = null,
    string? ProductName = null,
    string? CompanyName = null,
    string? OriginalFilename = null)
{
    public uint? SteamAppId { get; init; }
    public string? SteamType { get; init; }
    public uint? SteamGenreId { get; init; }
    public uint? SteamTagId { get; init; }
}

public sealed class AppRules
{
    private static readonly JsonSerializerOptions RuleJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private readonly ImmutableArray<AppRule> _rules;
    private readonly ImportedCatalog? _catalog;
    private static readonly Lazy<ImportedCatalog> BundledCatalog = new(() =>
    {
        using var json = typeof(AppRules).Assembly.GetManifestResourceStream("WindowsAppClassifier.Catalog.rules.json")
            ?? throw new InvalidOperationException("Missing bundled application catalog.");
        return ReadCatalog(json);
    });

    public AppRules(IEnumerable<AppRule>? customRules = null, bool includeBuiltInRules = true)
        : this(includeBuiltInRules, customRules, includeBuiltInRules)
    {
    }

    public AppRules(bool includeImportedCatalog, IEnumerable<AppRule>? customRules = null, bool includeBuiltInRules = true)
    {
        var rules = Validate(customRules);
        _rules = includeBuiltInRules ? rules.AddRange(BuiltInRules) : rules;
        _catalog = includeImportedCatalog ? BundledCatalog.Value : null;
    }

    private AppRules(ImmutableArray<AppRule> rules, ImportedCatalog catalog)
    {
        _rules = rules;
        _catalog = catalog;
    }

    public AppRules WithCatalog(Stream json) => new(_rules, ReadCatalog(json));

    private static ImmutableArray<AppRule> Validate(IEnumerable<AppRule>? customRules)
    {
        var rules = customRules?.ToImmutableArray() ?? [];
        foreach (var rule in rules)
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Category)
                || rule.Category.Split('.').Any(segment => segment.Length == 0
                    || segment.Any(c => !char.IsAsciiLetterOrDigit(c)))
                || (rule.SteamAppId is null && rule.SteamGenreId is null && rule.SteamTagId is null
                    && new[] { rule.Executable, rule.ProductName, rule.CompanyName, rule.OriginalFilename, rule.SteamType }
                        .All(string.IsNullOrWhiteSpace))
                || rule.SteamAppId is 0 || rule.SteamGenreId is 0 || rule.SteamTagId is 0
                || new[] { rule.DisplayName, rule.Executable, rule.ProductName, rule.CompanyName, rule.OriginalFilename, rule.SteamType }
                    .Any(value => value is not null && (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)))
                || rule.Executable?.IndexOfAny(['/', '\\', ':', '*', '?']) >= 0)
            {
                throw new ArgumentException("Invalid classification rule.", nameof(customRules));
            }
        }

        return rules;
    }

    public static AppRules FromJson(Stream json, bool includeBuiltInRules = true) =>
        new(ReadJson(json), includeBuiltInRules);

    private static AppRule[] ReadJson(Stream json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize<AppRule[]>(json, RuleJsonOptions)
            ?? throw new JsonException("Expected an array of rules.");
    }

    private static ImportedCatalog ReadCatalog(Stream json)
    {
        var rules = Validate(ReadJson(json));
        if (rules.Any(rule => (rule.Executable is null && (rule.ProductName is null || rule.CompanyName is null))
                              || rule.SteamAppId is not null || rule.SteamGenreId is not null
                              || rule.SteamTagId is not null || rule.SteamType is not null))
        {
            throw new ArgumentException("An imported rule must identify a Windows executable or a product and company.",
                nameof(json));
        }
        return new ImportedCatalog(rules);
    }

    internal (string DisplayName, string Category) Classify(
        ProcessImage image, SteamAppInfo? steam = null, EpicAppInfo? epic = null)
    {
        if (steam is not null && string.Equals(steam.Type, "Game", StringComparison.OrdinalIgnoreCase))
        {
            return (steam.Name, AppCategories.Game);
        }

        foreach (var rule in _rules)
        {
            if (MatchesImage(rule, image)
                && Matches(rule.SteamType, steam?.Type)
                && (rule.SteamAppId is null || rule.SteamAppId == steam?.AppId)
                && (rule.SteamGenreId is null || steam?.GenreIds.Contains(rule.SteamGenreId.Value) == true)
                && (rule.SteamTagId is null || steam?.TagIds.Contains(rule.SteamTagId.Value) == true))
            {
                return (rule.DisplayName ?? image.Executable, rule.Category);
            }
        }

        if (steam is null && epic is { IsGame: true })
        {
            return (epic.Name, AppCategories.Game);
        }

        var imported = _catalog?.Find(image);
        return imported is null ? (image.Executable, AppCategories.Unknown)
            : (imported.DisplayName ?? image.Executable, imported.Category);
    }

    private static bool MatchesImage(AppRule rule, ProcessImage image) =>
        Matches(rule.Executable, image.Executable)
        && Matches(rule.ProductName, image.Metadata.ProductName)
        && Matches(rule.CompanyName, image.Metadata.CompanyName)
        && Matches(rule.OriginalFilename, image.Metadata.OriginalFilename);

    private static bool Matches(string? expected, string? actual) =>
        expected is null || string.Equals(expected.Trim(), actual?.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed class ImportedCatalog(ImmutableArray<AppRule> rules)
    {
        private readonly ILookup<string, AppRule> _byExe = rules.Where(rule => rule.Executable is not null)
            .ToLookup(rule => rule.Executable!.Trim(), StringComparer.OrdinalIgnoreCase);
        private readonly ILookup<string, AppRule> _byProduct = rules.Where(rule => rule.Executable is null)
            .ToLookup(rule => rule.ProductName!.Trim(), StringComparer.OrdinalIgnoreCase);

        internal AppRule? Find(ProcessImage image)
        {
            if (image.Metadata.ProductName is { } product
                && _byProduct[product.Trim()].FirstOrDefault(rule => MatchesImage(rule, image)) is { } metadataRule)
            {
                return metadataRule;
            }
            return _byExe[image.Executable.Trim()].FirstOrDefault(rule => MatchesImage(rule, image));
        }
    }

    private static readonly AppRule[] BuiltInRules =
    [
        new(AppCategories.Capture, "ShareX") { SteamAppId = 400040 },
        new(AppCategories.Customization, "Wallpaper Engine") { SteamAppId = 431960 },
        new(AppCategories.Drawing, "Adobe Photoshop", "Photoshop.exe"),
        new(AppCategories.Drawing, "Krita", "krita.exe"),
        new(AppCategories.Drawing, "GIMP", ProductName: "GIMP", OriginalFilename: "gimp.exe"),
        new(AppCategories.Drawing, "Inkscape", "inkscape.exe"),
        new(AppCategories.Drawing, "Microsoft Paint", "mspaint.exe"),
        new(AppCategories.Drawing, "Paint.NET", "paintdotnet.exe"),
        new(AppCategories.Coding, "Visual Studio Code", "Code.exe"),
        new(AppCategories.Coding, "Visual Studio", "devenv.exe"),
        new(AppCategories.Coding, "JetBrains Rider", "rider64.exe"),
        new(AppCategories.Coding, "IntelliJ IDEA", "idea64.exe"),
        new(AppCategories.Coding, "Neovim", "nvim.exe"),
        new(AppCategories.Game, "Counter-Strike 2", "cs2.exe"),
        new(AppCategories.Game, "Dota 2", "dota2.exe"),
        new(AppCategories.Game, "Fortnite", "FortniteClient-Win64-Shipping.exe"),
        new(AppCategories.Game, "Minecraft for Windows", "Minecraft.Windows.exe"),
        new(AppCategories.Game, "Rocket League", "RocketLeague.exe"),
        new(AppCategories.Browser, "Microsoft Edge", "msedge.exe"),
        new(AppCategories.Browser, "Google Chrome", "chrome.exe"),
        new(AppCategories.Browser, "Mozilla Firefox", "firefox.exe"),
        new(AppCategories.Communication, "Discord", "Discord.exe"),
        new(AppCategories.Communication, "Microsoft Teams", "ms-teams.exe"),
        new(AppCategories.Media, "VLC", "vlc.exe"),
        new(AppCategories.Media, "Spotify", "Spotify.exe"),
        new(AppCategories.Productivity, "Microsoft Word", "WINWORD.EXE"),
        new(AppCategories.Productivity, "Microsoft Excel", "EXCEL.EXE"),
        new(AppCategories.System, "Windows Explorer", "explorer.exe"),
        new(AppCategories.System, "Task Manager", "Taskmgr.exe"),

        // Manually reviewed application identities. Keep installer and generic launcher names out.
        new(AppCategories.Coding, "API Monitor", "apimonitor-x86.exe"),
        new(AppCategories.Coding, "API Monitor", "apimonitor-x64.exe"),
        new(AppCategories.Coding, "CFF Explorer", "CFF Explorer.exe"),
        new(AppCategories.Coding, "x64dbg", "x32dbg.exe"),
        new(AppCategories.Coding, "x64dbg", "x64dbg.exe"),
        new(AppCategories.Coding, "x64dbg", "x96dbg.exe"),
        new(AppCategories.GameEmulation, "DuckStation", "duckstation-qt-x64-ReleaseLTCG.exe"),
        new(AppCategories.GameEmulation, "mGBA", "mGBA.exe"),
        new(AppCategories.GameEmulation, "PCSX2", "pcsx2-qt.exe"),
        new(AppCategories.GameEmulation, "RetroArch", "retroarch.exe"),
        new(AppCategories.GamingUtility, "AntiMicroX", "antimicrox.exe"),
        new(AppCategories.GamingUtility, "DS4Windows", "DS4Windows.exe"),
        new(AppCategories.GamingUtility, "DSAdvance", "DSAdvance.exe"),
        new(AppCategories.GamingUtility, "JoyShockMapper", "JoyShockMapper.exe"),
        new(AppCategories.GamingUtility, "Magpie", "Magpie.exe"),
        new(AppCategories.GamingUtility, "Sunshine", "sunshine.exe"),
        new(AppCategories.Media, "VirtualDub2", "VirtualDub2.exe"),
        new("Tool.Security", "KeePassXC", "KeePassXC.exe"),
        new("Tool.Utilities", "balenaEtcher", "balenaEtcher.exe"),
        new("Tool.Utilities", "WinDirStat", "WinDirStat.exe"),
        new(AppCategories.System, "HWiNFO", "HWiNFO64.exe"),
        new(AppCategories.System, "Process Monitor", "Procmon.exe")
    ];
}
