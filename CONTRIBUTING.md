# Contributing

Use English for public repository materials, including documentation, code comments, commit messages, issue reports, and pull requests. Keep examples synthetic and use only information intended for public distribution.

Put setup instructions and integration guides in the [project wiki](https://github.com/i218/WindowsAppClassifier/wiki). Keep the root README focused on what the project does and where to find its documentation.

Keep changes focused and include the verification you ran. Preserve the SDK's local-only operation and opt-in encrypted diagnostics.

Keep manually reviewed executable rules in `catalog/manual-rules.json`. The initial entries were checked against a supplied Discord application catalog snapshot. Use exact Windows executable names and verify the application's category. Skip path-dependent, shared, or ambiguous executables. Catalog update jobs manage the generated catalog separately.

## Catalog editions

Build with `-p:WacCatalogMode=Offline` (the default) or `-p:WacCatalogMode=Online`. Use separate artifact directories for the two editions. The SDK package IDs are `WindowsAppClassifier` and `WindowsAppClassifier.Online`. Each host uses one edition.

Both editions bundle the generated package catalog. The Offline edition also embeds the reviewed executable table and works without a connection. In the Online edition, a host explicitly calls `AppRules.TryWithGitHubCatalogAsync` to load the reviewed table once from the public `main` branch of this repository. When the return value is null, the host can keep its generated package catalog or use the Offline edition for a bundled snapshot. The API enables the request only with `WAC_API_ENABLED=1` and `WAC_GITHUB_CATALOG_ENABLED=1`. A configured `WAC_CATALOG_FILE` takes precedence.

The request contains no process data or credentials and uses a fixed HTTPS URL. GitHub can see standard connection metadata, including the client's IP address. The downloaded data affects classification labels and categories. It stays in memory, and the monitor does not make network requests.
