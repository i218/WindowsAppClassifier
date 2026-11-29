namespace WindowsAppClassifier;

/// <summary>Metadata for a local Epic installation matched to a running executable.</summary>
/// <param name="CatalogNamespace">The Epic catalog namespace.</param>
/// <param name="CatalogItemId">The item ID within the catalog namespace.</param>
/// <param name="AppName">The internal artifact name used by the launcher.</param>
/// <param name="Name">The display name from the installation manifest.</param>
/// <param name="IsGame">Whether the manifest confirms that this executable belongs to the game's launch or main process.</param>
public sealed record EpicAppInfo(string CatalogNamespace, string CatalogItemId, string AppName, string Name, bool IsGame);
