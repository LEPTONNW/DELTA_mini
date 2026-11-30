[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $StrataSource,
    [Parameter(Mandatory)][string] $CudaToolkit,
    [string] $BuildDirectory = (Join-Path $env:LOCALAPPDATA 'DELTA_mini\Strata\inkling-ram-cache-build'),
    [string] $VcToolsVersion = '14.44'
)

$ErrorActionPreference = 'Stop'
$revision = '8db8753d55850a1e36cf61db19faf8f08fa90f30'
$patch = Join-Path $PSScriptRoot 'InklingRamCache.patch'
$destination = Join-Path $PSScriptRoot 'Engine\Strata\v0.2.23\native\inkling'
if (-not (Test-Path -LiteralPath (Join-Path $destination 'strata-inkling.exe') -PathType Leaf)) {
    throw 'Run Prepare-Strata.ps1 before building the RAM cache engine.'
}

$StrataSource = (Resolve-Path -LiteralPath $StrataSource).Path
$CudaToolkit = (Resolve-Path -LiteralPath $CudaToolkit).Path
$BuildDirectory = [IO.Path]::GetFullPath($BuildDirectory)
$tree = Join-Path $BuildDirectory 'source'
$out = Join-Path $BuildDirectory 'out'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Visual Studio C++ build tools were not found.' }
$cmake = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
$ninja = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe'
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
$nvcc = Join-Path $CudaToolkit 'bin\nvcc.exe'
foreach ($dependency in @($cmake, $ninja, $vcvars, $nvcc, $patch)) {
    if (-not (Test-Path -LiteralPath $dependency -PathType Leaf)) { throw "Missing build file: $dependency" }
}

New-Item -ItemType Directory -Path $BuildDirectory -Force | Out-Null
if (-not (Test-Path -LiteralPath $tree)) {
    & git -C $StrataSource worktree add --detach $tree $revision
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the pinned Strata build worktree.' }
}
$head = & git -C $tree rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -ne $revision) { throw "Unexpected Strata revision in $tree" }
& git -C $tree apply --check $patch 2>$null
if ($LASTEXITCODE -eq 0) {
    & git -C $tree apply $patch
    if ($LASTEXITCODE -ne 0) { throw 'Could not apply the RAM cache patch.' }
} else {
    & git -C $tree apply --reverse --check $patch 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'The build worktree does not match the pinned RAM cache patch.' }
}

$env:VSLANG = '1033'
$setup = & cmd.exe /d /c ('call "' + $vcvars + '" -vcvars_ver=' + $VcToolsVersion + ' >nul && set')
if ($LASTEXITCODE -ne 0) { throw 'Could not initialize the Visual Studio build environment.' }
foreach ($line in $setup) {
    $at = $line.IndexOf('=')
    if ($at -gt 0) { [Environment]::SetEnvironmentVariable($line.Substring(0, $at), $line.Substring($at + 1), 'Process') }
}
$config = @(
    '-S', (Join-Path $tree 'engine'), '-B', $out, '-G', 'Ninja', "-DCMAKE_MAKE_PROGRAM=$ninja",
    '-DCMAKE_BUILD_TYPE=Release', '-DSTRATA_ENABLE_CUDA=ON', '-DSTRATA_BUILD_TESTS=OFF',
    '-DSTRATA_PORTABLE=ON', '-DSTRATA_NATIVE_EXPERTS=OFF', '-DSTRATA_OWN_CPU_QUANT=ON',
    '-DCMAKE_CUDA_ARCHITECTURES=75;80;86;89;120', "-DCMAKE_CUDA_COMPILER=$nvcc", "-DCUDAToolkit_ROOT=$CudaToolkit"
)
& $cmake @config
if ($LASTEXITCODE -ne 0) { throw 'Inkling CUDA configuration failed.' }
& $cmake --build $out --target strata-inkling -j 6
if ($LASTEXITCODE -ne 0) { throw 'Inkling CUDA build failed.' }

$built = Join-Path $out 'src\inkling2\strata-inkling.exe'
Copy-Item -LiteralPath $built -Destination (Join-Path $destination 'strata-inkling-delta-cache.exe')
