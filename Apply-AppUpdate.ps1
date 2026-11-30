$ErrorActionPreference = 'Stop'

function Move-UpdateItem([string] $source, [string] $destination) {
    if ([IO.Directory]::Exists($source)) {
        [IO.Directory]::Move($source, $destination)
    } else {
        [IO.File]::Move($source, $destination)
    }
}

$lock = $null
$log = $null
$parked = [Collections.Generic.List[string]]::new()
$installed = [Collections.Generic.List[string]]::new()
$canRestart = $false

try {
    if ($env:DELTA_MINI_UPDATE_JOB -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid update job.' }
    $root = [IO.Path]::GetFullPath($env:DELTA_MINI_UPDATE_ROOT)
    $updates = Join-Path $root '.delta-mini-update'
    $job = Join-Path $updates $env:DELTA_MINI_UPDATE_JOB
    $payload = Join-Path $job 'payload'
    $previous = Join-Path $job 'previous'
    $exe = Join-Path $root 'DELTA_mini.exe'

    foreach ($path in @($updates, $job, $payload)) {
        $item = Get-Item -LiteralPath $path -Force
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Invalid update directory: $path"
        }
    }
    $log = Join-Path $job 'update.log'
    $lock = [IO.File]::Open((Join-Path $updates 'apply.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    $app = Get-Process -Id ([int] $env:DELTA_MINI_UPDATE_PID) -ErrorAction SilentlyContinue
    if ($app -and $app.Path -eq $exe -and -not $app.WaitForExit(60000)) {
        throw 'DELTA MINI did not shut down within 60 seconds.'
    }
    $canRestart = $true

    $contents = @(Get-ChildItem -LiteralPath $payload -Force)
    foreach ($entry in $contents) {
        if ($entry.Name -in @('models', '.delta-mini-update') -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Invalid update entry: $($entry.Name)"
        }
    }
    if (-not [IO.File]::Exists((Join-Path $payload 'DELTA_mini.exe'))) { throw 'Update executable missing.' }
    if (Test-Path -LiteralPath $previous) { throw 'This update has already been attempted.' }
    [void] [IO.Directory]::CreateDirectory($previous)

    foreach ($entry in $contents) {
        $destination = Join-Path $root $entry.Name
        if (Test-Path -LiteralPath $destination) {
            Move-UpdateItem $destination (Join-Path $previous $entry.Name)
            $parked.Add($entry.Name)
        }
        Move-UpdateItem $entry.FullName $destination
        $installed.Add($entry.Name)
    }

    Start-Process -FilePath $exe -WorkingDirectory $root
} catch {
    $failure = $_.Exception.Message
    if ($canRestart) {
        try {
            foreach ($name in $installed) {
                Move-UpdateItem (Join-Path $root $name) (Join-Path $payload $name)
            }
            foreach ($name in $parked) {
                Move-UpdateItem (Join-Path $previous $name) (Join-Path $root $name)
            }
            Start-Process -FilePath $exe -WorkingDirectory $root -ArgumentList '--skip-app-update'
        } catch {
            $failure += "`nRollback or restart failed: $($_.Exception.Message)"
        }
    }
    if ($log) { [IO.File]::AppendAllText($log, $failure + [Environment]::NewLine) }
    Add-Type -AssemblyName PresentationFramework
    [void] [Windows.MessageBox]::Show("업데이트 설치를 완료하지 못했습니다.`n$failure", 'DELTA MINI 업데이트')
    exit 1
} finally {
    if ($lock) { $lock.Dispose() }
}
