[CmdletBinding()]
param(
    [string] $CacheDirectory = (Join-Path $env:LOCALAPPDATA 'DELTA_mini\Strata\downloads')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$release = 'v0.2.23'
$source = '4560d03793482ef367294cfbd86a4df8d5679e72'
$baseUrl = "https://github.com/Niko1221/Strata/releases/download/$release"
$engineRoot = Join-Path $PSScriptRoot 'Engine\Strata'
$destination = Join-Path $engineRoot $release
$requiredFiles = @(
    'bundle.json',
    'LICENSE-Strata.txt',
    'native\engine-component.json',
    'native\strata.exe',
    'native\strata-vision.exe',
    'native\cublas64_13.dll',
    'native\cublasLt64_13.dll',
    'control\BUNDLE.json',
    'control\strata.py',
    'control\python\python.exe'
)

function Get-VerifiedAsset([string] $Name, [string] $Url, [string] $Sha256)
{
    $path = Join-Path $CacheDirectory $Name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        $download = "$path.$([Guid]::NewGuid().ToString('N')).download"
        Write-Host "Downloading $Name"
        Invoke-WebRequest -Uri $Url -UseBasicParsing -OutFile $download
        if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $Sha256) {
            throw "SHA-256 verification failed for $download"
        }
        Move-Item -LiteralPath $download -Destination $path
    }
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $Sha256) {
        throw "The cached file has an unexpected SHA-256: $path"
    }
    $path
}

function Assert-RequiredFiles([string] $Directory)
{
    foreach ($entry in $requiredFiles) {
        $path = Join-Path $Directory $entry
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Missing Strata component: $path"
        }
    }
}

function Add-InklingComponent([string] $NativeDirectory)
{
    $target = Join-Path $NativeDirectory 'inkling'
    $engineHash = 'abfed236c93cca7a2de6c7cfbd2784dbfbc6aebeba9e8ab8b106e5e9ebaa7d28'
    if (Test-Path -LiteralPath $target) {
        $installed = Join-Path $target 'strata-inkling.exe'
        if ((Get-FileHash -LiteralPath $installed -Algorithm SHA256).Hash -ne $engineHash) {
            throw "Invalid Inkling engine hash: $installed"
        }
        return
    }

    $asset = 'strata-inkling-0.1.71-windows-x86_64-cuda-cuda13.tar.gz'
    $archive = Get-VerifiedAsset $asset "$baseUrl/$asset" '5acd1f226d7907b4a0775bf43ce7d17318a17d3812cdbe4d0e56369db6b8cdd5'
    $stage = Join-Path $NativeDirectory ('.inkling-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage | Out-Null
    $tar = Join-Path ([Environment]::SystemDirectory) 'tar.exe'
    # The Qwen and Inkling CUDA 13 bundles contain the same cuBLAS binaries.
    & $tar -xzf $archive -C $stage --exclude cublas64_13.dll --exclude cublasLt64_13.dll
    if ($LASTEXITCODE -ne 0) { throw "Could not extract $archive" }
    $component = Get-Content -Raw -LiteralPath (Join-Path $stage 'engine-component.json') | ConvertFrom-Json
    if ($component.version -ne '0.1.71' -or $component.build_id -ne '8db8753d5585+cuda13' -or
        $component.id -ne 'strata-inkling') {
        throw 'Unexpected Inkling engine component.'
    }
    foreach ($entry in $component.files) {
        $root = if ($entry.path -in 'cublas64_13.dll', 'cublasLt64_13.dll') { $NativeDirectory } else { $stage }
        if ((Get-FileHash -LiteralPath (Join-Path $root $entry.path) -Algorithm SHA256).Hash -ne $entry.sha256) {
            throw "Invalid hash for Inkling engine file $($entry.path)"
        }
    }
    [IO.Directory]::Move($stage, $target)
}

if (Test-Path -LiteralPath $destination) {
    Assert-RequiredFiles $destination
    New-Item -ItemType Directory -Path $CacheDirectory -Force | Out-Null
    Add-InklingComponent (Join-Path $destination 'native')
    Write-Host "Strata $release is prepared: $destination"
    return
}

New-Item -ItemType Directory -Path $CacheDirectory, $engineRoot -Force | Out-Null
$engineFile = 'strata-engine-0.1.70-windows-x86_64-cuda-cuda13.tar.gz'
$engineSha = 'b8a45d1c495af4ff37fe7a1db530646214ffee80a99145aefd856f2d9cfd6757'
$controlFile = 'strata-control-0.1.70-windows-x86_64.zip'
$controlSha = 'e820f85237464d8dcfbec3d65d39765a5b378a5f7de9067774c4d22781f6ed5a'
$engineArchive = Get-VerifiedAsset $engineFile "$baseUrl/$engineFile" $engineSha
$controlArchive = Get-VerifiedAsset $controlFile "$baseUrl/$controlFile" $controlSha
$license = Get-VerifiedAsset 'LICENSE-Strata.txt' "https://raw.githubusercontent.com/Niko1221/Strata/$source/LICENSE" '949b9b0aada7476006469e58ee4ffb0e0f68c2d9137e90a356757b61a09d37f0'

$staging = Join-Path $engineRoot ('.preparing-' + [Guid]::NewGuid().ToString('N'))
$native = Join-Path $staging 'native'
$control = Join-Path $staging 'control'
New-Item -ItemType Directory -Path $native, $control | Out-Null

$tar = Join-Path ([Environment]::SystemDirectory) 'tar.exe'
& $tar -xzf $engineArchive -C $native
if ($LASTEXITCODE -ne 0) { throw "Could not extract $engineArchive" }
& $tar -xf $controlArchive --exclude 'data/experimental-speed-projection' -C $control
if ($LASTEXITCODE -ne 0) { throw "Could not extract $controlArchive" }
Add-InklingComponent $native

$component = Get-Content -Raw -LiteralPath (Join-Path $native 'engine-component.json') | ConvertFrom-Json
$controlInfo = Get-Content -Raw -LiteralPath (Join-Path $control 'BUNDLE.json') | ConvertFrom-Json
if ($component.version -ne '0.1.70' -or $controlInfo.version -ne '0.1.70' -or
    $component.platform -ne 'windows-x86_64' -or $component.build_id -notlike '*+cuda13.0') {
    throw 'Unexpected Strata package version or CUDA variant.'
}
$architectureRequirements = @('sm_75', 'sm_86', 'sm_89', 'sm_120')
foreach ($architecture in $architectureRequirements) {
    if ($component.archs -notcontains $architecture) { throw "Strata package lacks $architecture" }
}
foreach ($file in $component.files) {
    $filePath = Join-Path $native $file.path
    if ((Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash -ne $file.sha256) {
        throw "Invalid hash for native engine file $($file.path)"
    }
}
if (Get-ChildItem -LiteralPath $staging -File -Recurse |
    Where-Object Extension -In '.gguf', '.safetensors', '.strata', '.ninfer', '.yskn') {
    throw 'The staged Strata runtime contains an unexpected model artifact.'
}

Copy-Item -LiteralPath $license -Destination (Join-Path $staging 'LICENSE-Strata.txt')
$manifest = [ordered]@{
    release = $release
    sourceCommit = $source
    engineVersion = $component.version
    controlVersion = $controlInfo.version
    backend = $component.backend
    variant = 'cuda13'
    architectures = $component.archs
    minimumNvidiaDriver = $component.min_driver.nvidia
    engineSha256 = $engineSha
    controlSha256 = $controlSha
}
$manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $staging 'bundle.json') -Encoding UTF8
Assert-RequiredFiles $staging

$rootPath = (Resolve-Path -LiteralPath $engineRoot).Path
$stagePath = (Resolve-Path -LiteralPath $staging).Path
$targetPath = [IO.Path]::GetFullPath($destination)
if ([IO.Path]::GetDirectoryName($stagePath) -ne $rootPath -or
    [IO.Path]::GetDirectoryName($targetPath) -ne $rootPath -or (Test-Path -LiteralPath $targetPath)) {
    throw 'Unexpected Strata extraction or destination path.'
}
[IO.Directory]::Move($stagePath, $targetPath)
Write-Host "Prepared Strata ${release}: $targetPath"
