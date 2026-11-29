using System.Text.Json;

namespace WindowsAppClassifier.Tests;

public sealed class PlatformEvidenceTests
{
    [Theory]
    [InlineData("XboxPcApp.exe", "Microsoft.GamingApp_8wekyb3d8bbwe", AppCategories.Launcher)]
    [InlineData("XboxPcAppCE.exe", "Microsoft.GamingApp_8wekyb3d8bbwe", AppCategories.Launcher)]
    [InlineData("XboxPcAppFT.exe", "Microsoft.GamingApp_8wekyb3d8bbwe", AppCategories.Launcher)]
    [InlineData("GameBar.exe", "Microsoft.XboxGamingOverlay_8wekyb3d8bbwe", AppCategories.GamingUtility)]
    public void XboxDefaultsRequireBothPackageIdentityAndExecutable(string exe, string family, string category)
    {
        var rules = new AppRules(includeImportedCatalog: false);
        var image = new ProcessImage(exe, null, default) { PackageFamilyName = family };

        Assert.Equal(category, rules.Classify(image).Category);
        Assert.Equal(AppCategories.Unknown, rules.Classify(image with { PackageFamilyName = "Unrelated_package" }).Category);
        Assert.Equal(AppCategories.Unknown, rules.Classify(image with { PackageFamilyName = null }).Category);
        Assert.Equal(AppCategories.Unknown, rules.Classify(image with { Executable = "helper.exe" }).Category);
    }

    [Fact]
    public void DiscordCanBeIdentifiedByItsOwnExecutableMetadata()
    {
        var rules = new AppRules(includeImportedCatalog: false);
        var image = new ProcessImage("renamed.exe", null, new("Discord", "Discord Inc.", "Discord.exe"));
        Assert.Equal(("Discord", AppCategories.Communication), rules.Classify(image));
        Assert.Equal(AppCategories.Unknown, rules.Classify(image with { Metadata = new("Discord", "Other", "Discord.exe") }).Category);
    }

    [Fact]
    public void NvidiaEvidenceAloneDoesNotClassifyAnExecutableAsAGame()
    {
        var image = new ProcessImage("sample.exe", null, default);
        var profile = new NvidiaProfileInfo("Sample profile");
        var rules = new AppRules([new AppRule(AppCategories.Game, Executable: "sample.exe")
        {
            NvidiaProfileName = "Sample profile"
        }]);
        Assert.Equal(AppCategories.Unknown, new AppRules().Classify(image, nvidia: profile).Category);
        Assert.Equal(AppCategories.Unknown, rules.Classify(image).Category);
        Assert.Equal(AppCategories.Game, rules.Classify(image, nvidia: profile).Category);
    }

    [Fact]
    public async Task OptionalProviderKeepsOnlyCurrentPathsAndPublishesItsSafeProfile()
    {
        var directory = Directory.CreateTempSubdirectory("WacPlatformTests-");
        var exe = Path.Combine(directory.FullName, "sample.exe");
        await File.WriteAllBytesAsync(exe, []);
        var image = new ProcessImage("sample.exe", exe, default) { PackageFamilyName = "Sample_package" };
        var profile = new NvidiaProfileInfo("Sample profile");
        var lookups = 0;
        var provider = new LocalNvidiaProvider(
            () => new TestSession(path =>
            {
                Assert.Equal(exe, path);
                lookups++;
                return profile;
            }), TimeProvider.System);

        try
        {
            Assert.Equal(profile, provider.ReadCurrent([image, image], default)[exe]);
            Assert.Equal(profile, provider.ReadCurrent([image], default)[exe]);
            Assert.Equal(1, lookups);
            Assert.Empty(provider.ReadCurrent([], default));
            Assert.Equal(profile, provider.ReadCurrent([image], default)[exe]);
            Assert.Equal(2, lookups);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var monitor = new AppMonitor(_ => [image], nvidia: provider);
            var snapshot = await monitor.CaptureAsync(deadline.Token);
            var app = Assert.Single(snapshot.Apps);
            Assert.Equal(profile, app.Nvidia);
            Assert.Equal("Sample_package", app.PackageFamilyName);
            Assert.Equal(AppCategories.Unknown, app.Category);
            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.DoesNotContain(directory.Name, json);
            Assert.Contains("\"nvidia\":{\"name\":\"Sample profile\"}", json);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void MissingNvidiaDriverProducesNoProfile()
    {
        var directory = Directory.CreateTempSubdirectory("WacPlatformTests-");
        try
        {
            var path = Path.Combine(directory.FullName, "sample.exe");
            File.WriteAllBytes(path, []);
            var provider = new LocalNvidiaProvider(() => null, TimeProvider.System);
            Assert.Null(provider.ReadCurrent([new("sample.exe", path, default)], default)[path]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class TestSession(Func<string, NvidiaProfileInfo?> lookup) : INvidiaProfileSession
    {
        public NvidiaProfileInfo? Find(string executable) => lookup(executable);
        public void Dispose() { }
    }
}
