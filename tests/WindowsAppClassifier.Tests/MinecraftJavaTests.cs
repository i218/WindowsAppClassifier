namespace WindowsAppClassifier.Tests;

public sealed class MinecraftJavaTests
{
    [Theory]
    [InlineData(""" "C:\Sample Java\javaw.exe" -Xmx4G -cp "C:\Sample Game\client.jar" net.minecraft.client.main.Main --accessToken synthetic """, true)]
    [InlineData("javaw.exe net.fabricmc.loader.impl.launch.knot.KnotClient", true)]
    [InlineData("javaw.exe org.quiltmc.loader.impl.launch.knot.KnotClient", true)]
    [InlineData("javaw.exe -p libs --add-opens java.base/java.lang=ALL-UNNAMED cpw.mods.bootstraplauncher.BootstrapLauncher --launchTarget forgeclient", true)]
    [InlineData("javaw.exe net.minecraftforge.bootstrap.ForgeBootstrap --launchTarget=forge_client", true)]
    [InlineData("javaw.exe net.neoforged.fml.startup.Client --fml.neoForgeVersion 26.3.0.118", true)]
    [InlineData("javaw.exe net.minecraft.launchwrapper.Launch --tweakClass net.minecraftforge.fml.common.launcher.FMLTweaker", true)]
    [InlineData("javaw.exe -cp libs org.prismlauncher.EntryPoint", true)]
    [InlineData("javaw.exe -cp libs org.multimc.EntryPoint", true)]
    [InlineData("java.exe -cp net.minecraft.client.main.Main sample.UnrelatedApp", false)]
    [InlineData("java.exe sample.UnrelatedApp net.minecraft.client.main.Main --launchTarget forgeclient", false)]
    [InlineData("java.exe net.fabricmc.loader.impl.launch.knot.KnotServer", false)]
    [InlineData("java.exe cpw.mods.bootstraplauncher.BootstrapLauncher --launchTarget forgeserver", false)]
    [InlineData("java.exe net.minecraftforge.bootstrap.ForgeBootstrap --launchTarget forge_server", false)]
    [InlineData("java.exe net.neoforged.fml.startup.Server --fml.neoForgeVersion 26.3.0.118", false)]
    [InlineData("java.exe cpw.mods.bootstraplauncher.BootstrapLauncher --launchTarget forgeclient --launchTarget forgeserver", false)]
    [InlineData("java.exe -jar server.jar net.minecraft.client.main.Main", false)]
    [InlineData("java.exe @launch-args.txt net.minecraft.client.main.Main", false)]
    public void RequiresClientEvidenceAtTheJavaEntryPoint(string commandLine, bool expected) =>
        Assert.Equal(expected, MinecraftJavaClient.MatchesCommandLine(commandLine.Trim().Append('\0').ToArray()));

    [Fact]
    public async Task CombinesMinecraftInstancesButKeepsOtherJavaProcesses()
    {
        var plain = new ProcessImage("javaw.exe", @"C:\Sample\Java\javaw.exe", default);
        var minecraft = plain with { IsMinecraftJava = true };
        var otherRuntime = minecraft with { Path = @"D:\Sample\Java\javaw.exe" };
        var monitor = new AppMonitor(_ => [plain, minecraft, otherRuntime], new AppRules(includeBuiltInRules: false));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var snapshot = await monitor.CaptureAsync(timeout.Token);

        Assert.Equal(2, snapshot.Apps.Length);
        Assert.Contains(snapshot.Apps, app =>
            app.DisplayName == "Minecraft: Java Edition" && app.Category == AppCategories.Game);
        Assert.Contains(snapshot.Apps, app => app.DisplayName == "javaw.exe" && app.Category == AppCategories.Unknown);
    }
}
