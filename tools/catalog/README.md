# Maintaining the application catalog

The SDK embeds [catalog/rules.json](../../catalog/rules.json) at build time. Its sources are Scoop Main, Scoop Extras, and the WinGet Community Repository. The generator uses confirmed portable executable names or pairs of product and publisher metadata. It excludes ambiguous identities and avoids treating installer file names as application executables. The running SDK reads local data only.

The [source manifest](../../catalog/sources.json) records revision pins, SHA-256 archive digests, and counts. Third-party terms are recorded in [catalog/THIRD-PARTY-NOTICES.txt](../../catalog/THIRD-PARTY-NOTICES.txt).

## Review updates on GitHub

**Catalog update review** runs daily at 04:23 UTC and can also be run manually on `main`. The `preview` option checks the proposed patch and displays its summary. Publishing a review PR requires the `CATALOG_PR_ENABLED=true` repository variable and repository permission for Actions to create PRs with the built-in `GITHUB_TOKEN`. One existing update PR blocks the creation of another. Review and merging are manual.

## Prepare a review patch locally

From the repository root on Windows:

```powershell
.\tools\Prepare-Patch.ps1
```

The script checks pinned source revisions, fetches changed archives by commit SHA, builds a temporary candidate, and runs `git apply --check`. It writes a patch under the ignored `patches/review/` directory. It does not apply the patch, commit, or push. After review, apply the patch manually and rebuild the SDK.

The script uses Python 3 and [requirements.txt](requirements.txt). Use `-Python` to select an interpreter, `-PythonModules` for separately installed modules, or `-OfflineSources` to use prepared archives. The ignored `patches/review/settings.json` can set `python` and the relative `pythonModules` path. See [update_catalog.py](update_catalog.py) for direct invocation.

## Regenerate from pinned archives

Put `scoop-main.tar.gz`, `scoop-extras.tar.gz`, and `winget.tar.gz` into a local input directory. Add a `revisions.json` file that maps their names without extensions to the full Git SHAs. Use the revisions listed in the source manifest. GitHub's public source archives are available at `https://codeload.github.com/<owner>/<repo>/tar.gz/<sha>`.

```powershell
$sourceDirectory = Read-Host 'Path to pinned catalog archives'
python -m pip install -r tools/catalog/requirements.txt
python tools/catalog/import_catalog.py --sources $sourceDirectory --output catalog
dotnet build WindowsAppClassifier.sln -c Release
```

The generator reads manifests from the archives without extracting or running their contents. Review the changes to the rules, revision pins, and third-party notices before committing.
