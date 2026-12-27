<#
    package.ps1 - build the PC power tools setup.

      .\package.ps1                     the <Version> in src\PcPowerTools\PcPowerTools.csproj
      .\package.ps1 -Version 1.2.0      another one (publish.ps1 passes it)
      ... -OutDir <dir>                 somewhere other than Releases\ (inside the repo)

    Writes, under OutDir (Releases\ by default, gitignored):

      PcPowerTools-X.Y.Z\              the package, staged: what the setup installs
      PcPowerTools-X.Y.Z-setup.exe     the setup - the one asset a GitHub release carries

    WHAT GOES IN is a self-contained, multi-file `dotnet publish` of the window
    (PcPowerTools.exe) and of the service (PcPowerTools.Service.exe) into one folder, README,
    LICENSE and THIRD_PARTY_NOTICES, compiled into a setup by Inno Setup 6 from
    installer\PcPowerTools.iss.

    The staged package is checked by scripts\Test-PublishOutput.ps1 (required
    files, then a launch smoke test against an isolated data folder) before the
    setup is compiled, so a setup whose app cannot start is never built.

    NEEDS the .NET SDK and Inno Setup 6 (winget install JRSoftware.InnoSetup).
#>
param(
    [string]$Version = "",
    [string]$OutDir = "Releases"
)

$ErrorActionPreference = "Stop"

$projectPath = "src\PcPowerTools\PcPowerTools.csproj"
$serviceProjectPath = "src\PcPowerTools.Service\PcPowerTools.Service.csproj"

# --- Helper Functions ---

function Resolve-RepoChildPath([string]$Path, [string]$Description) {
    if ([string]::IsNullOrWhiteSpace($Path)) {
        throw "$Description path is required."
    }

    $repoRoot = (Resolve-Path -LiteralPath $PSScriptRoot).Path
    $combined = if ([System.IO.Path]::IsPathRooted($Path)) {
        $Path
    } else {
        Join-Path $repoRoot $Path
    }
    $fullPath = [System.IO.Path]::GetFullPath($combined)

    $trimChars = [char[]]@(
        [System.IO.Path]::DirectorySeparatorChar,
        [System.IO.Path]::AltDirectorySeparatorChar
    )
    $repoTrimmed = $repoRoot.TrimEnd($trimChars)
    $pathTrimmed = $fullPath.TrimEnd($trimChars)
    $repoPrefix = $repoTrimmed + [System.IO.Path]::DirectorySeparatorChar

    if ($pathTrimmed -eq $repoTrimmed) {
        throw "$Description path must not be the repository root."
    }

    if (-not $fullPath.StartsWith($repoPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "$Description path must stay inside the repository: $fullPath"
    }

    return $fullPath
}

function Remove-RepoChildDirectoryIfExists([string]$Path, [string]$Description) {
    $fullPath = Resolve-RepoChildPath $Path $Description
    if (Test-Path -LiteralPath $fullPath -PathType Container) {
        Remove-Item -LiteralPath $fullPath -Recurse -Force
    } elseif (Test-Path -LiteralPath $fullPath) {
        throw "$Description path exists but is not a directory: $fullPath"
    }

    return $fullPath
}

# The Inno Setup compiler: on PATH, or where its installer put it (per user or for everyone).
function Find-Iscc {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $keys = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
            'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
            'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1'
    foreach ($key in $keys) {
        $dir = (Get-ItemProperty -Path $key -ErrorAction SilentlyContinue).InstallLocation
        if ($dir -and (Test-Path -LiteralPath (Join-Path $dir 'ISCC.exe'))) { return (Join-Path $dir 'ISCC.exe') }
    }
    throw 'Inno Setup 6 is not installed - winget install JRSoftware.InnoSetup'
}

function Get-PackageFiles([string]$Root) {
    $prefix = $Root.TrimEnd('\') + '\'
    return @(Get-ChildItem -LiteralPath $Root -Recurse -File -Force |
             ForEach-Object { $_.FullName.Substring($prefix.Length) } |
             Sort-Object)
}

# --- Execution ---

$repoRoot = (Resolve-Path -LiteralPath $PSScriptRoot).Path
$projectPath = Join-Path $repoRoot $projectPath
$serviceProjectPath = Join-Path $repoRoot $serviceProjectPath
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$projectXml = Get-Content -Raw -LiteralPath $projectPath
    $Version = $projectXml.Project.PropertyGroup.Version | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Version was not provided and no <Version> was found in $projectPath."
    }
}
$Version = $Version.Trim() -replace '^v', ''
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version '$Version' is not X.Y.Z - Check for Updates compares releases by those three numbers and nothing else."
}

$iscc = Find-Iscc
$OutDir = Resolve-RepoChildPath $OutDir "Output directory"
$name = "PcPowerTools-$Version"
$stage = Remove-RepoChildDirectoryIfExists (Join-Path $OutDir $name) "Package staging directory"
$setup = Join-Path $OutDir "$name-setup.exe"

# 1. Publish self-contained and MULTI-FILE, straight into the staging folder. Multi-file
#    rather than PublishSingleFile: a single-file host extracts its native parts to a temp
#    folder on every launch. The window and the service share the folder (and the runtime's
#    files, which are the same for both); each gets the one version.
Write-Host "--- Publishing (self-contained, multi-file) v$Version ---"
foreach ($project in @($projectPath, $serviceProjectPath)) {
    dotnet publish $project -c Release -r win-x64 --self-contained true --output $stage `
        /p:Version=$Version `
        /p:DebugType=None
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $project failed ($LASTEXITCODE)" }
}

# 2. Bundle the docs.
Copy-Item -LiteralPath (Join-Path $repoRoot "README.md") -Destination $stage
Copy-Item -LiteralPath (Join-Path $repoRoot "LICENSE.txt") -Destination $stage
Copy-Item -LiteralPath (Join-Path $repoRoot "THIRD_PARTY_NOTICES.txt") -Destination $stage

# 3. Does it start. The launch smoke runs PcPowerTools.exe from the staging folder, so the
#    file list is taken before it and must be the same after: anything the smoke
#    leaves there would otherwise ship.
$files = Get-PackageFiles $stage
& (Join-Path $repoRoot "scripts\Test-PublishOutput.ps1") -PublishDir $stage
$after = Get-PackageFiles $stage
$extra = @(Compare-Object -ReferenceObject $files -DifferenceObject $after | ForEach-Object { $_.InputObject })
if ($extra.Count -gt 0) {
    throw "The launch smoke changed the package's files:`n$($extra -join "`n")"
}

# 4. The setup.
Write-Host "--- Compiling $name-setup.exe ---"
if (Test-Path -LiteralPath $setup) { Remove-Item -LiteralPath $setup -Force }
& $iscc /Q "/DVersion=$Version" "/DSourceDir=$stage" "/O$OutDir" (Join-Path $repoRoot "installer\PcPowerTools.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed ($LASTEXITCODE)" }
if (-not (Test-Path -LiteralPath $setup -PathType Leaf)) { throw "ISCC did not write $setup" }
$sha = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()

Write-Host "`nPackaged $name ($($files.Count) files)"
Write-Host "  $setup"
Write-Host "  sha256 $sha"
