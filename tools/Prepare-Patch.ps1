[CmdletBinding()]
param(
    [string]$Python,
    [string]$PythonModules,
    [string]$OfflineSources,
    [string]$ReviewDirectory
)

$ErrorActionPreference = 'Stop'
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$localReview = Join-Path $project 'patches/review'
if (-not $ReviewDirectory) { $ReviewDirectory = $localReview }
$ReviewDirectory = [IO.Path]::GetFullPath($ReviewDirectory)

$settingsPath = Join-Path $localReview 'settings.json'
if (Test-Path -LiteralPath $settingsPath -PathType Leaf) {
    $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    if (-not $Python -and $settings.python -and (Test-Path -LiteralPath $settings.python -PathType Leaf)) {
        $Python = $settings.python
    }
    if (-not $PythonModules -and $settings.pythonModules) {
        $PythonModules = Join-Path $localReview $settings.pythonModules
    }
}

$pythonArgs = @()
if (-not $Python) {
    $pythonCommand = Get-Command python -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pythonCommand) {
        $Python = $pythonCommand.Source
    } else {
        $launcher = Get-Command py -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $launcher) {
            throw 'Python 3 is required for patch preparation. Set -Python or install Python and tools/catalog/requirements.txt.'
        }
        $Python = $launcher.Source
        $pythonArgs = @('-3')
    }
}

if ($PythonModules -and -not (Test-Path -LiteralPath $PythonModules -PathType Container)) {
    throw "The local Python dependency directory is unavailable: $PythonModules"
}

[void][IO.Directory]::CreateDirectory($ReviewDirectory)
$stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmssfffZ')
$token = [Guid]::NewGuid().ToString('N').Substring(0, 8)
$patchName = "catalog-$stamp-$token.patch"
$pending = Join-Path $ReviewDirectory ".catalog-$stamp-$token.pending.patch"
$patchPath = Join-Path $ReviewDirectory $patchName
$updater = Join-Path $PSScriptRoot 'catalog/update_catalog.py'

$arguments = @('--patch', $pending)
if ($OfflineSources) {
    $arguments += @('--offline-sources', (Resolve-Path -LiteralPath $OfflineSources).Path)
} else {
    $arguments += @('--cache', (Join-Path $ReviewDirectory 'cache'))
}

try {
    if ($PythonModules) {
        $bootstrap = 'import runpy,sys; sys.path.insert(0,sys.argv.pop(1)); script=sys.argv.pop(1); sys.path.insert(0,__import__("os").path.dirname(script)); sys.argv[0]=script; runpy.run_path(script,run_name="__main__")'
        $output = & $Python @pythonArgs -B -c $bootstrap $PythonModules $updater @arguments
    } else {
        $output = & $Python @pythonArgs -B $updater @arguments
    }
    if ($LASTEXITCODE -ne 0) {
        throw "The catalog updater stopped with exit code $LASTEXITCODE."
    }

    $result = $output -join [Environment]::NewLine | ConvertFrom-Json
    if ($result.status -eq 'unchanged') {
        return [pscustomobject]@{ Status = 'unchanged'; ReviewDirectory = $ReviewDirectory }
    }
    if ($result.status -ne 'patch-created' -or -not (Test-Path -LiteralPath $pending -PathType Leaf)) {
        throw 'The catalog updater returned an unexpected result.'
    }

    $trustedPath = $project.Replace('\', '/')
    git -c "safe.directory=$trustedPath" -C $project apply --check -- $pending
    if ($LASTEXITCODE -ne 0) {
        throw 'The candidate patch did not match the current catalog. Nothing was sent to review.'
    }

    [IO.File]::Move($pending, $patchPath)
    return [pscustomobject]@{
        Status = 'ready-for-review'
        Patch = $patchPath
        Added = $result.rules.added
        Removed = $result.rules.removed
        Changed = $result.rules.changed
        UpdatedSources = @($result.updatedSources.PSObject.Properties.Name) -join ', '
    }
}
finally {
    if (Test-Path -LiteralPath $pending -PathType Leaf) {
        Remove-Item -LiteralPath $pending
    }
}
