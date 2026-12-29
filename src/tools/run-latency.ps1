#requires -Version 7.4
# One prebuilt recorder and one prebuilt source per run. Never change the display mode.
param(
    [switch]$ApprovedDedicatedDesktop,
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Bin,
    [Parameter(Mandatory)][string]$OutDir,
    [ValidateSet('static','animated','fast')][string]$Motion = 'animated',
    [ValidateSet('ram_only','hybrid')][string]$Mode = 'ram_only',
    [ValidateSet('hevc','h264')][string]$Codec = 'hevc',
    [ValidateRange(1,3600)][int]$Seconds = 350,
    [switch]$Markers,
    [switch]$Fullscreen,
    [switch]$StressExports,
    [switch]$KeepClips,
    [switch]$Latency,
    [switch]$WithoutCounters,
    [ValidateRange(0,30)][int]$PauseReaderSeconds = 0
)
if (!$ApprovedDedicatedDesktop) { throw 'Desktop test blocked. Obtain separate approval for a dedicated desktop.' }
$ErrorActionPreference = 'Stop'
if ($Markers -and $Motion -eq 'static') { throw 'Static control has no markers.' }
if (Test-Path -LiteralPath $OutDir) { throw 'Use an unused output directory.' }
$dir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutDir)
$log = "$dir-source.csv"
if (Test-Path -LiteralPath $log) { throw 'Use a fresh source log.' }
$start = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $Source).Path)
$start.UseShellExecute = $false
foreach ($arg in $Motion, ($Seconds + 10), $log) { $start.ArgumentList.Add("$arg") }
if ($Markers) { $start.ArgumentList.Add('markers') }
if ($Fullscreen) { $start.ArgumentList.Add('fullscreen') }
$start.ArgumentList.Add('--approved-dedicated-desktop')
$pattern = [Diagnostics.Process]::Start($start)
try {
    Start-Sleep -Seconds 2
    if ($pattern.HasExited) { throw "Pattern exited early. Check $log" }
    & "$PSScriptRoot/benchmark-clippy.ps1" -ApprovedDedicatedDesktop -Bin $Bin -OutDir $dir -Mode $Mode -Codec $Codec `
        -Seconds $Seconds -Latency:$Latency -StressExports:$StressExports -KeepClips:$KeepClips `
        -PauseReaderSeconds $PauseReaderSeconds -WithoutCounters:$WithoutCounters
    $pattern.WaitForExit()
    if ($pattern.ExitCode) { throw "Pattern failed. Check $log" }
    Move-Item -LiteralPath $log -Destination "$dir/source.csv"
    Get-FileHash -LiteralPath $start.FileName | ForEach-Object Hash | Set-Content "$dir/source.sha256"
} catch {
    # Stop only this test pattern when the recorder failed to start.
    if (!$pattern.HasExited) { [void]$pattern.CloseMainWindow() }
    throw
} finally {
    $pattern.WaitForExit()
    $pattern.Dispose()
}
