using System.Text;

namespace WindowsAppClassifier.Tests;

public sealed class ClassificationTests
{
    [Theory]
    [InlineData("CS2.EXE", AppCategories.Game)]
    [InlineData("krita.exe", AppCategories.Drawing)]
    [InlineData("Code.exe", AppCategories.Coding)]
    [InlineData("chrome.exe", AppCategories.Browser)]
    [InlineData("steam.exe", AppCategories.Unknown)]
    [InlineData("javaw.exe", AppCategories.Unknown)]
    [InlineData("pservice.exe", AppCategories.Unknown)]
    [InlineData("helper.exe", AppCategories.Unknown)]
    [InlineData("TeamViewer_Desktop.exe", AppCategories.Unknown)]
    [InlineData("mstsc.exe", AppCategories.Unknown)]
    public void BuiltInCatalogUsesExactExecutableNames(string name, string category)
    {
        var rules = new AppRules(includeImportedCatalog: false);
        Assert.Equal(category, rules.Classify(new ProcessImage(name, null, default)).Category);
    }

    [Theory]
    [InlineData("Cyberpunk2077.exe", "Cyberpunk 2077", AppCategories.Game)]
    [InlineData("Hades.exe", "Hades", AppCategories.Game)]
    [InlineData("League of Legends.exe", "League of Legends", AppCategories.Game)]
    [InlineData("LoR.exe", "Legends of Runeterra", AppCategories.Game)]
    [InlineData("VALORANT-Win64-Shipping.exe", "VALORANT", AppCategories.Game)]
    [InlineData("Warframe.x64.exe", "Warframe", AppCategories.Game)]
    [InlineData("LeagueClient.exe", "League of Legends Client", AppCategories.Launcher)]
    [InlineData("RiotClientServices.exe", "Riot Client", AppCategories.Launcher)]
    [InlineData("obs64.exe", "OBS Studio", AppCategories.Capture)]
    [InlineData("blender.exe", "Blender", AppCategories.Modeling3D)]
    [InlineData("apimonitor-x86.exe", "API Monitor", AppCategories.Coding)]
    [InlineData("apimonitor-x64.exe", "API Monitor", AppCategories.Coding)]
    [InlineData("CFF Explorer.exe", "CFF Explorer", AppCategories.Coding)]
    [InlineData("x32dbg.exe", "x64dbg", AppCategories.Coding)]
    [InlineData("x64dbg.exe", "x64dbg", AppCategories.Coding)]
    [InlineData("x96dbg.exe", "x64dbg", AppCategories.Coding)]
    [InlineData("duckstation-qt-x64-ReleaseLTCG.exe", "DuckStation", AppCategories.GameEmulation)]
    [InlineData("mGBA.exe", "mGBA", AppCategories.GameEmulation)]
    [InlineData("pcsx2-qt.exe", "PCSX2", AppCategories.GameEmulation)]
    [InlineData("retroarch.exe", "RetroArch", AppCategories.GameEmulation)]
    [InlineData("antimicrox.exe", "AntiMicroX", AppCategories.GamingUtility)]
    [InlineData("DS4Windows.exe", "DS4Windows", AppCategories.GamingUtility)]
    [InlineData("DSAdvance.exe", "DSAdvance", AppCategories.GamingUtility)]
    [InlineData("JoyShockMapper.exe", "JoyShockMapper", AppCategories.GamingUtility)]
    [InlineData("Magpie.exe", "Magpie", AppCategories.GamingUtility)]
    [InlineData("sunshine.exe", "Sunshine", AppCategories.GamingUtility)]
    [InlineData("VirtualDub2.exe", "VirtualDub2", AppCategories.Media)]
    [InlineData("KeePassXC.exe", "KeePassXC", "Tool.Security")]
    [InlineData("balenaEtcher.exe", "balenaEtcher", "Tool.Utilities")]
    [InlineData("WinDirStat.exe", "WinDirStat", "Tool.Utilities")]
    [InlineData("HWiNFO64.exe", "HWiNFO", AppCategories.System)]
    [InlineData("Procmon.exe", "Process Monitor", AppCategories.System)]
    public void ReviewedApplicationsMatchSpecificExecutableNames(string executable, string name, string category)
    {
        var rules = new AppRules();
        var image = new ProcessImage(executable.ToUpperInvariant(), null, default);
        Assert.Equal((name, category), rules.Classify(image));
    }

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("launcher.exe")]
    [InlineData("SteamSetup.exe")]
    [InlineData("VALORANT.exe")]
    [InlineData("LeagueClientUxRenderer.exe")]
    [InlineData("Lion.exe")]
    public void AmbiguousExecutablesAndHelpersDoNotMatchBuiltInRules(string executable)
    {
        var rules = new AppRules(includeImportedCatalog: false);
        Assert.Equal(AppCategories.Unknown, rules.Classify(new(executable, null, default)).Category);
    }

    [Theory]
    [InlineData("parsecd.exe", null, "Parsec")]
    [InlineData("TeamViewer.exe", null, "TeamViewer")]
    [InlineData("TeamViewerQS.exe", null, "TeamViewer QuickSupport")]
    [InlineData("TeamViewer_Service.exe", null, "TeamViewer Service")]
    [InlineData("AnyDesk.exe", null, "AnyDesk")]
    [InlineData("mstsc.exe", "Microsoft Corporation", "Remote Desktop Connection")]
    public void RemoteAccessRulesWorkWithOrWithoutAnImportedCatalog(string executable, string? company, string name)
    {
        var image = new ProcessImage(executable.ToUpperInvariant(), null, new(null, company, null));
        Assert.Equal((name, AppCategories.RemoteAccess), new AppRules().Classify(image));
        Assert.Equal((name, AppCategories.RemoteAccess), new AppRules(includeImportedCatalog: false).Classify(image));
    }

    [Fact]
    public void JsonRulesMatchAllFieldsAndOverrideBuiltIns()
    {
        using var json = new MemoryStream(Encoding.UTF8.GetBytes("""
            [
              {
                "category": "Tool.Custom",
                "displayName": "Renamed editor",
                "executable": "code.exe",
                "productName": "Editor",
                "companyName": "My Studio",
                "originalFilename": "Editor.exe"
              }
            ]
            """));
        var rules = AppRules.FromJson(json);
        Assert.Equal(("Renamed editor", "Tool.Custom"), rules.Classify(
            new ProcessImage("CODE.EXE", null, new ImageMetadata("editor", "My Studio", "Editor.exe"))));
        Assert.Equal(AppCategories.Coding, rules.Classify(
            new ProcessImage("Code.exe", null, new ImageMetadata("Editor", "Another Studio", "Editor.exe"))).Category);
        Assert.Equal(AppCategories.Coding, rules.Classify(new ProcessImage("Code.exe", null, default)).Category);
        Assert.Equal(AppCategories.Unknown, new AppRules(includeBuiltInRules: false)
            .Classify(new ProcessImage("Code.exe", null, default)).Category);
    }

    [Theory]
    [InlineData(400040u, "ShareX", "ShareX.exe", AppCategories.Capture)]
    [InlineData(431960u, "Wallpaper Engine", "wallpaper64.exe", AppCategories.Customization)]
    public void BuiltInSteamRulesMatchByAppId(uint appId, string name, string executable, string category)
    {
        var rules = new AppRules(includeImportedCatalog: false);
        var image = new ProcessImage(executable, null, default);
        var steam = new SteamAppInfo(appId, name, "Application", [], []);

        Assert.Equal((name, category), rules.Classify(image, steam));
        Assert.Equal((name, category), rules.Classify(image with { Executable = "helper.exe" }, steam));
        Assert.Equal(AppCategories.Unknown, rules.Classify(image).Category);
        Assert.Equal(AppCategories.Unknown, rules.Classify(image, steam with { AppId = 1 }).Category);
    }

    [Fact]
    public void InvalidRulesAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new AppRules([new AppRule(AppCategories.Game)]));
        using var json = new MemoryStream("""[{"category":"Game","executble":"x.exe"}]"""u8.ToArray());
        Assert.Throws<System.Text.Json.JsonException>(() => AppRules.FromJson(json));
    }

    [Fact]
    public void ImportedRulesRunAfterExactSteamAndManualRules()
    {
        var manual = new AppRules(includeImportedCatalog: false,
            customRules: [new AppRule(AppCategories.Drawing, Executable: "custom.exe")]);
        using var json = new MemoryStream("""
            [
              {"category":"Tool.Coding","executable":"ShareX.exe"},
              {"category":"Tool.Coding","executable":"custom.exe"},
              {"category":"Communication","executable":"chat.exe"},
              {"category":"Productivity","productName":"Office Example","companyName":"Example Co"}
            ]
            """u8.ToArray());
        var rules = manual.WithCatalog(json);
        var shareX = new SteamAppInfo(400040, "ShareX", "Application", [], []);

        Assert.Equal(AppCategories.Capture, rules.Classify(new("ShareX.exe", null, default), shareX).Category);
        Assert.Equal(AppCategories.Drawing, rules.Classify(new("custom.exe", null, default)).Category);
        Assert.Equal(AppCategories.Communication, rules.Classify(new("CHAT.EXE", null, default)).Category);
        Assert.Equal(AppCategories.Productivity,
            rules.Classify(new("unlisted.exe", null, new("Office Example", "Example Co", null))).Category);
        Assert.Equal(AppCategories.Unknown,
            rules.Classify(new("unlisted.exe", null, new("Office Example", "Other Co", null))).Category);
    }

    [Fact]
    public void BundledCatalogLoadsThroughTheDefaultEntryPoint()
    {
        var telegram = new ProcessImage("telegram.exe", null, new("Telegram Desktop", "Telegram FZ-LLC", null));
        Assert.Equal(AppCategories.Communication, new AppRules().Classify(telegram).Category);
        Assert.Equal(AppCategories.Unknown, new AppRules(includeImportedCatalog: false).Classify(telegram).Category);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("llama.cpp", "ggml-org")]
    [InlineData("Tabby", null)]
    [InlineData(null, "TabbyML")]
    public void SharedLlamaServerExecutableKeepsItsNameWithoutTabbyIdentity(string? product, string? company)
    {
        var image = new ProcessImage("llama-server.exe", null, new(product, company, null));
        Assert.Equal(("llama-server.exe", AppCategories.Unknown), new AppRules().Classify(image));
    }

    [Theory]
    [InlineData("TABBY.EXE", null, null)]
    [InlineData("llama-server.exe", "Tabby", "TabbyML")]
    public void BundledCatalogIdentifiesTabbyByExactExecutableOrProductAndPublisher(
        string executable, string? product, string? company)
    {
        var image = new ProcessImage(executable, null, new(product, company, null));
        Assert.Equal(("Tabby", AppCategories.Coding), new AppRules().Classify(image));
    }

    [Theory]
#if !WAC_ONLINE_CATALOG
    [InlineData("PROJECTZOMBOID64.EXE", "Project Zomboid", AppCategories.Game)]
    [InlineData("aseprite.exe", "Aseprite", AppCategories.Drawing)]
    public void BundledManualCatalogMatchesExactExe(string executable, string name, string category)
    {
        var image = new ProcessImage(executable, null, default);
        Assert.Equal((name, category), new AppRules().Classify(image));
        Assert.Equal(AppCategories.Unknown, new AppRules(includeImportedCatalog: false).Classify(image).Category);
    }
#else
    [InlineData("ProjectZomboid64.exe")]
    [InlineData("aseprite.exe")]
    public void OnlineEditionStartsWithoutManualCatalog(string executable)
    {
        Assert.Equal(AppCategories.Unknown, new AppRules().Classify(new(executable, null, default)).Category);
    }
#endif

    [Theory]
    [InlineData("dotnet.exe")]
    [InlineData("UnityCrashHandler64.exe")]
    [InlineData("deadbydaylight.exe")]
    public void BundledManualCatalogSkipsSharedAndLauncherExecutables(string executable)
    {
        Assert.Equal(AppCategories.Unknown, new AppRules().Classify(new(executable, null, default)).Category);
    }
}
