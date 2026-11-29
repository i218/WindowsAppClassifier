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

    var diagnosticsDirectory = Environment.GetEnvironmentVariable("WAC_DIAGNOSTICS_DIR");
    var publicKey = Environment.GetEnvironmentVariable("WAC_DIAGNOSTICS_PUBLIC_KEY_PEM");
    if ((diagnosticsDirectory is null) != (publicKey is null))
    {
        throw new ArgumentException("Both diagnostics options are required.");
    }

    var diagnostics = diagnosticsDirectory is null ? null : new EncryptedDiagnostics(diagnosticsDirectory, publicKey!);
    var monitor = new AppMonitor(rules, diagnostics: diagnostics);
    await using var app = LocalApi.Create(settings, monitor);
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
