[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string[]] $Architecture = @('x64', 'arm64'),
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $Version = '0.1.0',
    [string] $WorkerPython = "$PSScriptRoot\..\.venv-x64\Scripts\python.exe"
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$WorkerPython = (Resolve-Path $WorkerPython).Path
$output = Join-Path $root "artifacts\release\$Version"

function Invoke-Checked {
    param([string] $File, [string[]] $Arguments)
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$File failed with exit code $LASTEXITCODE."
    }
}

function Copy-RuntimeTree {
    param([string] $Source, [string] $Destination, [string[]] $ExcludeDirectories = @())
    $arguments = @($Source, $Destination, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP',
        '/XF', '*.pyc', '*.pyo', '/XD', '__pycache__') + $ExcludeDirectories
    & robocopy @arguments | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "Failed to copy runtime files from $Source."
    }
}

$pythonInfo = & $WorkerPython -E -s -B -c @'
import importlib.metadata as m, json, pathlib, sys, sysconfig
print(json.dumps({
    "base": sys.base_prefix,
    "packages": sysconfig.get_path("purelib"),
    "platform": sysconfig.get_platform(),
    "version": sys.version.split()[0],
    "installed": {d.metadata["Name"].lower().replace("_", "-").replace(".", "-"): d.version for d in m.distributions()},
}))
'@
if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the worker Python environment.' }
$python = $pythonInfo | ConvertFrom-Json
if ($python.platform -ne 'win-amd64' -or $python.version -notlike '3.12.*') {
    throw 'Build with an x64 Python 3.12 worker environment (including on ARM64).'
}
$expectedPackages = @{}
foreach ($line in Get-Content "$root\worker\requirements-lock.txt") {
    if ($line -match '^([^#=]+)==(.+)$') {
        $name = $Matches[1].ToLowerInvariant().Replace('_', '-').Replace('.', '-')
        $installed = $python.installed.PSObject.Properties[$name]
        if ($null -eq $installed -or $installed.Value -ne $Matches[2]) {
            throw "Worker dependency $line is not installed. Install worker\requirements-lock.txt."
        }
        $expectedPackages[$name] = $Matches[2]
    }
}
foreach ($name in $python.installed.PSObject.Properties.Name) {
    if (-not $expectedPackages.ContainsKey($name) -and $name -notin @('pip', 'setuptools', 'wheel')) {
        throw "Unexpected worker package $name. Use a dedicated environment with only the locked dependencies."
    }
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path $vswhere)) {
    throw 'Visual Studio C++ Build Tools are required to bundle the redistributable runtime DLLs.'
}
$visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $visualStudio) { throw 'Visual Studio C++ Build Tools were not found.' }

foreach ($arch in $Architecture) {
    $platform = if ($arch -eq 'arm64') { 'ARM64' } else { 'x64' }
    $stage = Join-Path $output "$arch\RemindMe"
    if (Test-Path $stage) {
        throw "Release staging directory already exists: $stage. Use a new version or remove that specific build first."
    }
    Invoke-Checked dotnet @('publish', "$root\src\Reminders.App\Reminders.App.csproj",
        '-c', 'Release', '-r', "win-$arch", "-p:Platform=$platform",
        '--self-contained', 'true', '-p:WindowsAppSDKSelfContained=true',
        '-p:PublishReadyToRun=false', '-p:PublishTrimmed=false',
        '-p:DebugType=none', '-p:DebugSymbols=false', "-p:Version=$Version",
        '-o', $stage, '--nologo', '-v', 'q')

    $crt = Get-ChildItem "$visualStudio\VC\Redist\MSVC\*\$arch\Microsoft.VC*.CRT" -Directory |
        Sort-Object FullName -Descending |
        Select-Object -ExpandProperty FullName |
        Select-Object -First 1
    if (-not $crt) { throw "The $arch Visual C++ redistributable DLLs are not installed." }
    Copy-Item "$crt\*.dll" $stage

    $runtime = Join-Path $stage 'python'
    New-Item $runtime -ItemType Directory -Force | Out-Null
    foreach ($pattern in @('python.exe', 'python*.dll', 'vcruntime*.dll', 'LICENSE*')) {
        Copy-Item (Join-Path $python.base $pattern) $runtime
    }
    Copy-RuntimeTree "$($python.base)\DLLs" "$runtime\DLLs"
    Copy-RuntimeTree "$($python.base)\Lib" "$runtime\Lib" @('site-packages', 'test', 'idlelib', 'tkinter', 'turtledemo', 'ensurepip')
    Copy-RuntimeTree $python.packages "$runtime\Lib\site-packages" @('pip', 'pip-*.dist-info')
    New-Item "$stage\worker" -ItemType Directory | Out-Null
    Copy-Item "$root\worker\*.py" "$stage\worker"
    Copy-Item "$root\worker\requirements*.txt" "$stage\worker"
    # Ship bytecode so the first sign-in doesn't spend seconds compiling Python (slow under ARM64 emulation).
    & "$runtime\python.exe" -E -s -m compileall -q -j 0 --invalidation-mode unchecked-hash "$runtime\Lib" "$stage\worker" | Out-Null
    if ($LASTEXITCODE -ne 0) { Write-Warning "Some Python files in the $arch runtime could not be precompiled." }
    Copy-Item "$root\README.md" "$stage\README.md"
    Copy-Item "$root\THIRD-PARTY-NOTICES.md" "$stage\THIRD-PARTY-NOTICES.md"

    $notices = New-Item "$stage\licenses" -ItemType Directory -Force
    $assets = Get-Content "$root\src\Reminders.App\obj\project.assets.json" -Raw | ConvertFrom-Json
    foreach ($library in $assets.libraries.PSObject.Properties) {
        if ($library.Value.type -ne 'package') { continue }
        $packageName = $library.Name.Replace('/', '-')
        foreach ($cache in $assets.packageFolders.PSObject.Properties.Name) {
            $package = Join-Path $cache $library.Value.path
            if (-not (Test-Path $package)) { continue }
            $files = Get-ChildItem $package -File |
                Where-Object Name -Match '^(license|notice|third.party.notice|copying)'
            if ($files) {
                $destination = New-Item "$($notices.FullName)\$packageName" -ItemType Directory -Force
                $files | Copy-Item -Destination $destination.FullName
            }
        }
    }
    $runtimeConfig = Get-Content "$stage\Reminders.App.runtimeconfig.json" -Raw | ConvertFrom-Json
    $framework = $runtimeConfig.runtimeOptions.includedFrameworks |
        Where-Object name -EQ 'Microsoft.NETCore.App'
    if (-not $framework) { throw 'The published app is not .NET self-contained.' }
    $runtimePack = $assets.packageFolders.PSObject.Properties.Name |
        ForEach-Object { Join-Path $_ "microsoft.netcore.app.runtime.win-$arch\$($framework.version)" } |
        Where-Object { Test-Path $_ } |
        Select-Object -First 1
    if (-not $runtimePack) { throw 'The .NET runtime license source could not be found.' }
    $dotnetNotices = New-Item "$($notices.FullName)\dotnet" -ItemType Directory -Force
    Copy-Item "$runtimePack\LICENSE.TXT", "$runtimePack\THIRD-PARTY-NOTICES.TXT" $dotnetNotices.FullName

    Push-Location $stage
    try {
        $health = & "$runtime\python.exe" -E -s -B -m worker.self_check
        if ($LASTEXITCODE -ne 0) { throw "The bundled $arch worker failed its offline check." }
        $check = $health | ConvertFrom-Json
        if ($check.status -ne 'ok' -or -not $check.runtime_is_local) {
            throw 'The worker is not using its bundled runtime.'
        }
        Write-Host "Bundled worker passed ($arch): $health"
    }
    finally {
        Pop-Location
    }

    @{
        application = 'Remind Me'
        version = $Version
        architecture = $arch
        python = $python.version
        signing = 'unsigned'
        workerCheck = $check
    } | ConvertTo-Json -Depth 4 | Set-Content "$stage\release.json" -Encoding utf8

    $zip = Join-Path $output "RemindMe-$Version-win-$arch.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        (Split-Path $stage -Parent), $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($zip))" |
        Set-Content "$zip.sha256" -Encoding ascii
    Write-Host "Created $zip"
}
