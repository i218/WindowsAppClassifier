using WindowsAppClassifier;
using WindowsAppClassifier.Api;

if (Environment.GetEnvironmentVariable("WAC_API_ENABLED") != "1")
{
    Console.Error.WriteLine("WindowsAppClassifier API is disabled. Set WAC_API_ENABLED=1 to opt in.");
    return 0;
}

try
{
    var settings = ApiSettings.Load();
    var rulesPath = Environment.GetEnvironmentVariable("WAC_RULES_FILE");
    AppRules? rules = null;
    if (rulesPath is not null)
    {
        using var json = File.OpenRead(LocalFiles.Validate(rulesPath, directory: false));
        rules = AppRules.FromJson(json);
    }

    var catalogPath = Environment.GetEnvironmentVariable("WAC_CATALOG_FILE");
    if (catalogPath is not null)
    {
        using var json = File.OpenRead(LocalFiles.Validate(catalogPath, directory: false));
        rules = (rules ?? new AppRules(includeImportedCatalog: false)).WithCatalog(json);
    }
#if WAC_ONLINE_CATALOG
    else if (Environment.GetEnvironmentVariable("WAC_GITHUB_CATALOG_ENABLED") == "1")
    {
        rules ??= new AppRules();
        rules = await rules.TryWithGitHubCatalogAsync() ?? rules;
    }
#endif

    var diagnostics = ApiSettings.LoadDiagnostics(Environment.GetEnvironmentVariable);
    var includeNvidiaProfiles = Environment.GetEnvironmentVariable("WAC_NVIDIA_PROFILES_ENABLED") == "1";
    var includeMinecraftJava = Environment.GetEnvironmentVariable("WAC_MINECRAFT_JAVA_ENABLED") == "1";
    var monitor = new AppMonitor(includeNvidiaProfiles, includeMinecraftJava, rules, diagnostics: diagnostics);
    var obsReader = ApiSettings.LoadObs(Environment.GetEnvironmentVariable);
    using var obs = obsReader is null ? null : new ObsActivityCache(obsReader.ReadAsync, TimeSpan.FromSeconds(1));
    await using var app = LocalApi.Create(settings, monitor, obs);
    using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);

    var scan = monitor.RunAsync(shutdown.Token);
    try
    {
        await app.StartAsync(shutdown.Token);
        var stopping = app.WaitForShutdownAsync();
        if (await Task.WhenAny(scan, stopping) == scan)
        {
            app.Lifetime.StopApplication();
            await scan;
        }
        await stopping;
    }
    finally
    {
        await shutdown.CancelAsync();
        await scan;
    }
    return 0;
}
catch (Exception e) when (e is not OutOfMemoryException)
{
    // Configuration strings and runtime exceptions can contain sensitive host data.
    Console.Error.WriteLine("WindowsAppClassifier API stopped with an error. Check the local configuration and port.");
    return 1;
}
