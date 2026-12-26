# Set up a clean Windows (10/11 x64) environment for developing, testing, and publishing codeView.
# Invoked via setup-windows.bat or directly with PowerShell.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Show-Usage {
    @'
Usage: setup-windows.bat [--check-only] [--skip-ide] [--skip-restore] [--help]

Options:
  --check-only    Inspect installed tools without installing or modifying files.
  --skip-ide      Skip Visual Studio Code and recommended extensions.
  --skip-restore  Skip dotnet tool restore and dotnet restore.
  --help, -h      Show this help message and exit.
'@
}

$CheckOnly = $false
$SkipIde = $false
$SkipRestore = $false

foreach ($arg in $args) {
    switch ($arg) {
        '--check-only'   { $CheckOnly = $true }
        '--skip-ide'     { $SkipIde = $true }
        '--skip-restore' { $SkipRestore = $true }
        '--help'         { Show-Usage; exit 0 }
        '-h'             { Show-Usage; exit 0 }
        default {
            [Console]::Error.WriteLine((Show-Usage))
            exit 2
        }
    }
}

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location $RepoRoot

$MissingRequired = $false
$DotnetDir = if ($env:DOTNET_INSTALL_DIR) { $env:DOTNET_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet' }
$DotnetToolsDir = Join-Path $env:USERPROFILE '.dotnet\tools'
$DotnetInstallUrl = if ($env:CODEVIEW_DOTNET_INSTALL_URL) { $env:CODEVIEW_DOTNET_INSTALL_URL } else { 'https://dot.net/v1/dotnet-install.ps1' }

function Write-Step([string]$Index, [string]$Title) {
    Write-Host ""
    Write-Host "[$Index] $Title"
}

function Write-Ok([string]$Message) {
    Write-Host "  [OK]       $Message"
}

function Write-Missing([string]$Message) {
    Write-Host "  [MISSING]  $Message"
    $script:MissingRequired = $true
}

function Write-Optional([string]$Message) {
    Write-Host "  [OPTIONAL] $Message"
}

function Refresh-SessionPath {
    $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $parts = @()
    if (Test-Path $DotnetDir) { $parts += $DotnetDir }
    if (Test-Path $DotnetToolsDir) { $parts += $DotnetToolsDir }
    if ($machinePath) { $parts += ($machinePath -split ';') }
    if ($userPath) { $parts += ($userPath -split ';') }
    $env:Path = ($parts | Where-Object { $_ -and $_.Trim() -ne '' } | Select-Object -Unique) -join ';'
    if (Test-Path $DotnetDir) {
        $env:DOTNET_ROOT = $DotnetDir
    }
}

function Add-UserPathEntry([string]$Entry) {
    $current = [Environment]::GetEnvironmentVariable('Path', 'User')
    $items = @()
    if ($current) { $items = $current -split ';' | Where-Object { $_ -and $_.Trim() -ne '' } }
    if ($items -notcontains $Entry) {
        $updated = (@($Entry) + $items) -join ';'
        [Environment]::SetEnvironmentVariable('Path', $updated, 'User')
    }
}

function Get-RequiredSdkVersion {
    $globalJson = Join-Path $RepoRoot 'global.json'
    if (-not (Test-Path $globalJson)) {
        throw 'global.json not found.'
    }
    $data = Get-Content -Path $globalJson -Raw -Encoding UTF8 | ConvertFrom-Json
    $version = [string]$data.sdk.version
    if ([string]::IsNullOrWhiteSpace($version)) {
        throw 'Could not read sdk.version from global.json.'
    }
    return $version.Trim()
}

# Validate global.json latestPatch policy (allowPrerelease=false).
function Test-SdkVersionSatisfies([string]$Installed, [string]$Required) {
    if ($Installed -match '-' -or $Required -match '-') { return $false }
    if ($Installed -notmatch '^(\d+)\.(\d+)\.(\d+)$') { return $false }
    $iMaj = [int]$Matches[1]; $iMin = [int]$Matches[2]; $iPat = [int]$Matches[3]
    if ($Required -notmatch '^(\d+)\.(\d+)\.(\d+)$') { return $false }
    $rMaj = [int]$Matches[1]; $rMin = [int]$Matches[2]; $rPat = [int]$Matches[3]
    if ($iMaj -ne $rMaj -or $iMin -ne $rMin) { return $false }
    if ([math]::Floor($iPat / 100) -ne [math]::Floor($rPat / 100)) { return $false }
    return ($iPat -ge $rPat)
}

function Find-RequiredDotnetSdk([string]$Required) {
    $cmd = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if (-not $cmd) { return $null }
    $lines = & $cmd.Source --list-sdks 2>$null
    foreach ($line in $lines) {
        if ($line -match '^([^\s]+)\s') {
            $ver = $Matches[1]
            if (Test-SdkVersionSatisfies -Installed $ver -Required $Required) {
                return $ver
            }
        }
    }
    return $null
}

function Test-GitVersionOk {
    $cmd = Get-Command git.exe -ErrorAction SilentlyContinue
    if (-not $cmd) { return $null }
    $out = (& $cmd.Source --version 2>$null) | Out-String
    if ($out -match 'git version (\d+)\.(\d+)') {
        $maj = [int]$Matches[1]; $min = [int]$Matches[2]
        if ($maj -gt 2 -or ($maj -eq 2 -and $min -ge 23)) {
            return $out.Trim()
        }
    }
    return $null
}

function Find-VsCppTools {
    $pf86 = ${env:ProgramFiles(x86)}
    if (-not $pf86) { return $null }
    $vswhere = Join-Path $pf86 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere)) { return $null }
    $path = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($path)) {
        return $path.Trim()
    }
    return $null
}

function Test-PythonLauncherOk {
    $py = Get-Command py.exe -ErrorAction SilentlyContinue
    if (-not $py) { return $null }
    $out = (& $py.Source -3 --version 2>&1) | Out-String
    if ($LASTEXITCODE -eq 0 -and $out -match 'Python 3\.') {
        return $out.Trim()
    }
    return $null
}

function Find-CodeCli {
    $cmd = Get-Command code.cmd -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Microsoft VS Code\bin\code.cmd'),
        (Join-Path $env:ProgramFiles 'Microsoft VS Code\bin\code.cmd')
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return $c }
    }
    return $null
}

function Install-WingetPackage([string]$PackageId, [string[]]$ExtraArgs = @()) {
    $winget = Get-Command winget.exe -ErrorAction SilentlyContinue
    if (-not $winget) {
        throw "winget is required to install $PackageId. Install 'App Installer' from Microsoft Store first."
    }
    $argsList = @(
        'install', '--id', $PackageId, '--exact', '--source', 'winget',
        '--accept-package-agreements', '--accept-source-agreements'
    ) + $ExtraArgs
    & $winget.Source @argsList
    if ($LASTEXITCODE -ne 0) {
        throw "winget install failed for $PackageId (exit code $LASTEXITCODE)."
    }
    Refresh-SessionPath
}

function Get-RecommendedExtensions {
    $extFile = Join-Path $RepoRoot '.vscode\extensions.json'
    if (-not (Test-Path $extFile)) { return @() }
    $data = Get-Content -Path $extFile -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($null -eq $data.recommendations) { return @() }
    return @($data.recommendations | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

Refresh-SessionPath
$RequiredSdk = Get-RequiredSdkVersion

Write-Host '=== codeView Windows Development Setup ==='
Write-Host "Repository: $RepoRoot"
Write-Host "Required .NET SDK (global.json latestPatch): $RequiredSdk"

# [1/8] winget availability
Write-Step '1/8' 'winget (Windows Package Manager)'
$WingetCmd = Get-Command winget.exe -ErrorAction SilentlyContinue
if ($WingetCmd) {
    Write-Ok "winget ($(& $WingetCmd.Source --version))"
} else {
    if ($CheckOnly) {
        Write-Missing "winget (install 'App Installer' from Microsoft Store)"
    } else {
        throw "winget is not installed. Install 'App Installer' from Microsoft Store, then re-run setup-windows.bat."
    }
}

# [2/8] Git for Windows (>= 2.23.0)
Write-Step '2/8' 'Git for Windows (>= 2.23.0)'
$GitInfo = Test-GitVersionOk
if ($GitInfo) {
    Write-Ok $GitInfo
} elseif ($CheckOnly) {
    Write-Missing 'Git for Windows (>= 2.23.0)'
} else {
    Write-Host '  Installing Git.Git via winget...'
    Install-WingetPackage -PackageId 'Git.Git'
    $GitInfo = Test-GitVersionOk
    if (-not $GitInfo) { throw 'Git was installed but Git >= 2.23.0 was not found in PATH.' }
    Write-Ok $GitInfo
}

# [3/8] Python 3 + py launcher
Write-Step '3/8' 'Python 3 (py launcher)'
$PyInfo = Test-PythonLauncherOk
if ($PyInfo) {
    Write-Ok $PyInfo
} elseif ($CheckOnly) {
    Write-Missing 'Python 3 with py launcher (py.exe -3)'
} else {
    Write-Host '  Installing Python.Python.3.12 via winget...'
    Install-WingetPackage -PackageId 'Python.Python.3.12'
    $PyInfo = Test-PythonLauncherOk
    if (-not $PyInfo) { throw 'Python 3 was installed but `py -3` is not available.' }
    Write-Ok $PyInfo
}

# [4/8] Visual Studio 2022 Build Tools (Desktop development with C++)
Write-Step '4/8' 'Visual Studio C++ Build Tools (Native AOT prerequisite)'
$VsPath = Find-VsCppTools
if ($VsPath) {
    Write-Ok "VS C++ Tools ($VsPath)"
} elseif ($CheckOnly) {
    Write-Missing 'Visual Studio 2022 Build Tools (Microsoft.VisualStudio.Component.VC.Tools.x86.x64)'
} else {
    Write-Host '  Installing Microsoft.VisualStudio.2022.BuildTools (VCTools workload; may prompt UAC and take several minutes)...'
    Install-WingetPackage -PackageId 'Microsoft.VisualStudio.2022.BuildTools' -ExtraArgs @(
        '--override', '--wait --passive --norestart --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended'
    )
    $VsPath = Find-VsCppTools
    if (-not $VsPath) { throw 'Build Tools finished, but VC.Tools.x86.x64 was not detected by vswhere.exe.' }
    Write-Ok "VS C++ Tools ($VsPath)"
}

# [5/8] .NET SDK (global.json latestPatch)
Write-Step '5/8' ".NET SDK ($RequiredSdk, latestPatch)"
$FoundSdk = Find-RequiredDotnetSdk -Required $RequiredSdk
if ($FoundSdk) {
    Write-Ok ".NET SDK $FoundSdk"
} elseif ($CheckOnly) {
    Write-Missing ".NET SDK $RequiredSdk (latestPatch, non-prerelease)"
} else {
    Write-Host "  Installing .NET SDK $RequiredSdk into $DotnetDir..."
    $tempScript = Join-Path ([System.IO.Path]::GetTempPath()) ("codeview-dotnet-install-" + [Guid]::NewGuid().ToString('N') + '.ps1')
    try {
        Invoke-WebRequest -Uri $DotnetInstallUrl -OutFile $tempScript -UseBasicParsing
        & $tempScript -Version $RequiredSdk -InstallDir $DotnetDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet-install.ps1 failed (exit code $LASTEXITCODE)." }
    } finally {
        if (Test-Path $tempScript) { Remove-Item -Path $tempScript -Force -ErrorAction SilentlyContinue }
    }
    [Environment]::SetEnvironmentVariable('DOTNET_ROOT', $DotnetDir, 'User')
    Add-UserPathEntry $DotnetDir
    Add-UserPathEntry $DotnetToolsDir
    Refresh-SessionPath
    $FoundSdk = Find-RequiredDotnetSdk -Required $RequiredSdk
    if (-not $FoundSdk) { throw ".NET SDK $RequiredSdk was not found after installation." }
    Write-Ok ".NET SDK $FoundSdk installed ($DotnetDir)"
}

# [6/8] .NET global tool: dotnet-coverage
Write-Step '6/8' 'dotnet-coverage (GUI coverage)'
if (Get-Command dotnet-coverage.exe -ErrorAction SilentlyContinue) {
    Write-Ok "dotnet-coverage ($((Get-Command dotnet-coverage.exe).Source))"
} elseif ($CheckOnly) {
    Write-Missing 'dotnet-coverage (run: dotnet tool install --global dotnet-coverage)'
} else {
    Write-Host '  Installing dotnet-coverage globally...'
    & dotnet.exe tool install --global dotnet-coverage
    if ($LASTEXITCODE -ne 0) { throw "Failed to install dotnet-coverage (exit code $LASTEXITCODE)." }
    Add-UserPathEntry $DotnetToolsDir
    Refresh-SessionPath
    Write-Ok 'dotnet-coverage installed'
}

# [7/8] Visual Studio Code (+ recommended extensions) & GitHub CLI (optional)
Write-Step '7/8' 'IDE and CLI tools (VS Code, extensions, gh)'
if ($SkipIde) {
    Write-Optional 'VS Code skipped (--skip-ide)'
} else {
    $CodeCli = Find-CodeCli
    if ($CodeCli) {
        Write-Ok "VS Code ($CodeCli)"
    } elseif ($CheckOnly) {
        Write-Missing 'Visual Studio Code'
    } else {
        Write-Host '  Installing Microsoft.VisualStudioCode via winget...'
        Install-WingetPackage -PackageId 'Microsoft.VisualStudioCode'
        $CodeCli = Find-CodeCli
        if (-not $CodeCli) { throw 'VS Code installed, but code.cmd was not found.' }
        Write-Ok "VS Code installed ($CodeCli)"
    }

    if ($CodeCli) {
        $installedExts = @(& $CodeCli --list-extensions 2>$null | ForEach-Object { $_.Trim().ToLowerInvariant() })
        foreach ($ext in (Get-RecommendedExtensions)) {
            if ($installedExts -contains $ext.ToLowerInvariant()) {
                Write-Ok "VS Code extension: $ext"
            } elseif ($CheckOnly) {
                Write-Missing "VS Code extension: $ext"
            } else {
                Write-Host "  Installing VS Code extension: $ext"
                & $CodeCli --install-extension $ext
                if ($LASTEXITCODE -ne 0) { throw "Failed to install VS Code extension $ext." }
                Write-Ok "VS Code extension installed: $ext"
            }
        }
    }
}

$GhCmd = Get-Command gh.exe -ErrorAction SilentlyContinue
if ($GhCmd) {
    Write-Ok "GitHub CLI ($($GhCmd.Source))"
} elseif ($CheckOnly) {
    Write-Optional 'GitHub CLI (gh) not installed (optional for PR/Issue workflows)'
} else {
    Write-Host '  Installing GitHub.cli via winget...'
    Install-WingetPackage -PackageId 'GitHub.cli'
    Write-Ok 'GitHub CLI installed'
}

# [8/8] Restore repository tools and NuGet packages
Write-Step '8/8' 'Repository restore (.config/dotnet-tools.json & codeView.slnx)'
if ($SkipRestore) {
    Write-Optional 'Restore skipped (--skip-restore)'
} elseif ($CheckOnly) {
    Write-Optional 'Restore skipped (--check-only)'
} else {
    & dotnet.exe tool restore --tool-manifest (Join-Path $RepoRoot '.config\dotnet-tools.json')
    if ($LASTEXITCODE -ne 0) { throw "dotnet tool restore failed (exit code $LASTEXITCODE)." }
    & dotnet.exe restore (Join-Path $RepoRoot 'codeView.slnx') --locked-mode --disable-parallel `
        -p:PublishAot=false -p:CodeViewPerformanceProbe=false -m:1 -nr:false
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed (exit code $LASTEXITCODE)." }
    Write-Ok 'Repository tools and packages restored'
}

Write-Host ''
if ($CheckOnly) {
    if ($MissingRequired) {
        [Console]::Error.WriteLine('RESULT: Missing required tools detected. Run setup-windows.bat to install them.')
        exit 1
    }
    Write-Host 'RESULT: All required Windows development tools are installed.'
    exit 0
}

@'
=== Setup complete ===
If this is a new installation, open a new Command Prompt / PowerShell window to pick up PATH updates.

Next steps:
  test-windows.bat           rem Unit tests + Python tools tests (auto-publishes app if missing)
  test-gui-windows.bat       rem Native GUI validation checks
  build-windows.bat          rem Native AOT win-x64 publish
'@ | Write-Host
