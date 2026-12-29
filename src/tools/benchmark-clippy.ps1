#requires -Version 7.4
# One scenario per invocation. Use a published profiling-capable build, never an install folder.
# Only explicitly scheduled exports persist temporarily in the new, isolated run directory.
param(
    [switch]$ApprovedDedicatedDesktop,
    [Parameter(Mandatory)][string]$OutDir,
    [string]$Bin,
    [ValidateSet('reference','ram_only','hybrid')][string]$Mode = 'reference',
    [ValidateSet('hevc','h264')][string]$Codec = 'hevc',
    [ValidateRange(1,3600)][int]$Seconds = 390,
    [switch]$Latency,
    [switch]$WithoutCounters,
    [ValidateRange(0,30)][int]$PauseReaderSeconds = 0,
    [int]$ReferencePid = 0,
    [switch]$NoAudio,
    [switch]$Microphone,
    [switch]$Export,
    [switch]$StressExports,
    [switch]$KeepClips,
    [switch]$NoGpu,
    [ValidateRange(500,5000)][int]$IntervalMs = 1000
)
if (!$ApprovedDedicatedDesktop) { throw 'Desktop test blocked. Obtain separate approval for a dedicated desktop.' }
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutDir) { throw 'Use an unused output directory.' }
if ($StressExports -and ($Export -or $Mode -eq 'reference' -or $Seconds -notin 350,1800,3600)) { throw 'Use -StressExports with 350, 1800 or 3600 seconds, without -Export.' }
if ($Latency -and $Mode -eq 'reference') { throw 'Latency tracing requires an isolated recording.' }
if ($WithoutCounters -and ($Latency -or $Mode -eq 'reference' -or $Seconds -lt 330)) { throw 'Use -WithoutCounters for an isolated control of >=330 s without -Latency.' }
if ($PauseReaderSeconds -and (!$Latency -or $Seconds -lt ($PauseReaderSeconds + 10))) { throw 'Reader pause requires -Latency and at least 10 extra seconds.' }
if ($KeepClips -and !$StressExports) { throw 'Use -KeepClips only for export stress validation.' }
if ($Microphone -and ($NoAudio -or $Export -or $StressExports -or $Mode -eq 'reference')) { throw 'Microphone comparison requires audio and no exports.' }
if ($Export -and ($Seconds -lt 380 -or $Mode -eq 'reference')) { throw 'Exports require at least 380 seconds of capture.' }
$dir = (New-Item -ItemType Directory -Path $OutDir).FullName
$before = @(Get-Process Clippy -ErrorAction SilentlyContinue | ForEach-Object Id)
$target = $ReferencePid
$meta = [ordered]@{
    start_utc=[DateTime]::UtcNow.ToString('o'); mode=$Mode; seconds=$Seconds; codec=$Codec
    audio=!$NoAudio; microphone=[bool]$Microphone; exports=($Export -or $StressExports); interval_ms=$IntervalMs; gpu=!$NoGpu
    stress=[bool]$StressExports; latency=[bool]$Latency; pause_reader_s=$PauseReaderSeconds
    counters_off=[bool]$WithoutCounters
    existing_pids=$before; target_pid=$target
}
$run = $null
$child = $null
if ($Mode -eq 'reference') {
    $meta.audio = $meta.microphone = $meta.codec = $null
}
try {
    if ($Mode -ne 'reference') {
        if (!$Bin) { throw 'Specify -Bin with a published Clippy directory.' }
        $run = (New-Item -ItemType Directory -Path (Join-Path $env:TEMP ("clippy-profile-" + [guid]::NewGuid().ToString('N')))).FullName
        foreach ($file in 'Clippy.exe','clippy_nvenc.dll') {
            Copy-Item -LiteralPath (Join-Path $Bin $file) -Destination $run
        }
        # A stock WinExe would allocate a console for --debug and save a final recording.
        # Check the Native AOT option string before starting any capture.
        if (![Text.Encoding]::Unicode.GetString([IO.File]::ReadAllBytes("$run/Clippy.exe")).Contains('--profile-replay')) {
            throw 'Rebuild the profiling-capable win-x64 Native AOT binary first.'
        }
        $config = [ordered]@{
            BufferStorageMode=$Mode; MaxBufferMemoryMB=1024; ShortClipSeconds=30; LongClipSeconds=180
            VideoEncoder='nvenc_direct'; VideoCodec=$Codec; VideoBitrateMbps=6
            AudioEncoder='media_foundation'; AudioDevice='default'; IgnoreDiscord=$true; RecordMicrophone=[bool]$Microphone
            NotificationType='none'; PlaySoundNotification=$false; CheckForUpdates=$false
            OutputFolder=(Join-Path $run 'clips'); LogsFolder=(Join-Path $run 'logs'); MaxClipsFolderSizeGB=0
        }
        $config | ConvertTo-Json | Set-Content -LiteralPath "$run/config.json"
        $options = @('--record',"$Seconds",'--debug','--profile-replay')
        if ($WithoutCounters) { $options += '--without-counters' }
        if (!$NoAudio) { $options += '--audio' }
        if ($Export) { $options += @('--export-at=330','--export-dur=30') }
        if ($StressExports) { $options += @('--export-at=210','--export-dur=30','--stress-exports') }
        # Drain both pipes asynchronously. File redirection can stall Console.WriteLine
        # inside the capture lock on a busy disk. The run is bounded to one hour.
        $start = [Diagnostics.ProcessStartInfo]::new("$run/Clippy.exe")
        $start.WorkingDirectory = $run
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $start.RedirectStandardError = $true
        $start.Environment['TEMP'] = $start.Environment['TMP'] = $run
        $start.Environment['CLIPPY_PROFILE'] = if ($WithoutCounters) { '0' } else { '1' }
        $start.Environment['CLIPPY_LATENCY'] = if ($Latency) { '1' } else { '0' }
        foreach ($arg in $options) { $start.ArgumentList.Add($arg) }
        $child = [Diagnostics.Process]::Start($start)
        $stderr = $child.StandardError.ReadToEndAsync()
        $prefix = ''
        if ($PauseReaderSeconds) {
            # Fault injection in the parent only. Let NVENC and audio start,
            # then stop draining one pipe for a bounded, reported interval.
            try {
                while ($null -ne ($line = $child.StandardOutput.ReadLine())) {
                    $prefix += $line + [Environment]::NewLine
                    if ($line.StartsWith('[sample] ')) { break }
                }
                $meta.reader_pause_utc = [DateTime]::UtcNow.ToString('o')
                Start-Sleep -Seconds $PauseReaderSeconds
                $meta.reader_resume_utc = [DateTime]::UtcNow.ToString('o')
            } finally { $stdout = $child.StandardOutput.ReadToEndAsync() }
        } else { $stdout = $child.StandardOutput.ReadToEndAsync() }
        $meta.output_capture = 'async'
        $target = $child.Id
        $meta.target_pid = $target
        $meta.binary_sha256 = (Get-FileHash "$run/Clippy.exe").Hash
        $meta.bridge_sha256 = (Get-FileHash "$run/clippy_nvenc.dll").Hash
    }
    $meta | ConvertTo-Json | Set-Content "$dir/run.json"
    if ($target -and $Seconds -gt 30) {
        Start-Sleep -Seconds 6
        & "$PSScriptRoot/trace-clippy.ps1" -ProcId $target -Out "$dir/start-threads.csv"
        & "$PSScriptRoot/memory-clippy.ps1" -ProcId $target -Out "$dir/start-va.csv"
    }
    $sampleFor = if ($StressExports) { $Seconds - 12 } elseif ($child) { [Math]::Max(1,$Seconds - 16) } else { $Seconds }
    & "$PSScriptRoot/watch-clippy.ps1" -ProcId $target -Seconds $sampleFor -Out "$dir/monitor.csv" `
        -IntervalMs $IntervalMs -ThreadCsv "$dir/threads.csv" -NoGpu:$NoGpu
    if ($target -and $Seconds -gt 30 -and (!$child -or !$child.HasExited)) {
        & "$PSScriptRoot/trace-clippy.ps1" -ProcId $target -Out "$dir/end-threads.csv"
        & "$PSScriptRoot/memory-clippy.ps1" -ProcId $target -Out "$dir/end-va.csv"
    }
    if ($child) {
        $child.WaitForExit()
        if ($Latency) { Copy-Item -LiteralPath "$run/capture.bin" -Destination $dir }
        $lines = ($prefix + $stdout.GetAwaiter().GetResult()) -split '\r?\n'
        $samples = @($lines -match '^\[sample\] ' -replace '^\[sample\] ','')
        if ($child.ExitCode -or (!$WithoutCounters -and !$samples.Count)) { throw "Profiler failed, exit $($child.ExitCode)" }
        if ($WithoutCounters) {
            $marks = @($lines -match '^\[allocation\] ' -replace '^\[allocation\] ','')
            if ($marks.Count -ne 2 -or $samples.Count) { throw 'Missing control interval or counters enabled.' }
            @('elapsed,alloc_total') + $marks | Set-Content "$dir/allocations.csv"
        }
        @('utc,elapsed,received,admitted,skipped,encoded,repeated,repeat_checks,repeat_busy,video_packets,audio_packets,callbacks,payload,allocated,pool,pending,video_queue_peak,audio_queue_peak,spool_bytes,spool_writes,alloc_total,heap,gen0,gen1,gen2,pause_ms,contentions,video_depth') + $samples | Set-Content "$dir/replay.csv"
        @('utc,seconds,stage,ms,ws,private,peak_ws,alloc_total,heap,pause_ms') + @($lines -match '^\[export\] ' -replace '^\[export\] ','') | Set-Content "$dir/export.csv"
        @('utc,elapsed,index,generation,concurrent,compacted,pause1_ms,pause2_ms,rents,hits,new_bytes,small,medium,big,large_alloc,very_large_alloc,returns,cached_returns,max_gap_ms,gaps') + @($lines -match '^\[memory\] ' -replace '^\[memory\] ','') | Set-Content "$dir/memory.csv"
        $native = @($stderr.GetAwaiter().GetResult() -split '\r?\n' | Where-Object { $_ -match '^\[nvenc-profile\]' })
        @('stage,calls,mean_us,p50_us,p95_us,p99_us,max_us,overflow') + @($native | ForEach-Object {
            (($_ -split ' ' | Select-Object -Skip 1) -replace '^[^=]+=','') -join ','
        }) | Set-Content "$dir/nvenc.csv"
        $meta.video = @($lines -match '^Encoding \d+x\d+ into the ring')
        $meta.sessions = @($lines -match '^\[nvenc-direct\] NVENC session open')
        $meta.mic_failures = @($lines -match 'Microphone: .*failed|Microphone: capture ended').Count
        $meta.mic_opened = (Test-Path "$run/logs/update.log") -and
            (Select-String -Quiet -SimpleMatch 'Microphone (capture start)' -LiteralPath "$run/logs/update.log")
        $meta.encode_failures = @($lines -match 'a picture was not encoded').Count
        $meta.mft = [bool]($lines -match '^\[mft\] audio encoder')
        $meta.stdout_bytes = [Text.Encoding]::UTF8.GetByteCount($prefix + $stdout.Result)
        $meta.stderr_bytes = [Text.Encoding]::UTF8.GetByteCount($stderr.Result)
        $meta.log_bytes = (Get-ChildItem "$run/logs" -File | Measure-Object Length -Sum).Sum
        $meta.spool_directory = Test-Path "$run/Clippy/spool"
        $meta.mp4_bytes = @(Get-ChildItem "$run/clips" -Filter '*.mp4' | Sort-Object Name | ForEach-Object Length)
        if ($WithoutCounters -eq [bool]$native.Count -or ($Export -and $meta.mp4_bytes.Count -ne 2)) { throw 'Unexpected NVENC data or export count.' }
        if ($StressExports) {
            $expected = if ($Seconds -eq 350) { 6 } else { $Seconds / 150 }
            if ($meta.mp4_bytes.Count -ne $expected) { throw "Expected $expected exports, got $($meta.mp4_bytes.Count)." }
            if ($KeepClips) { Copy-Item -LiteralPath "$run/clips" -Destination "$dir/clips" -Recurse }
        }
    }
} finally {
    $meta.end_utc = [DateTime]::UtcNow.ToString('o')
    $meta.remaining_pids = @(Get-Process Clippy -ErrorAction SilentlyContinue | ForEach-Object Id)
    $meta | ConvertTo-Json | Set-Content "$dir/run.json"
    # Never stop any recorder. Wait for the bounded test run and remove only its own scratch files.
    if ($child) { $child.WaitForExit(); $child.Dispose() }
    if ($run -and (Split-Path $run -Leaf) -match '^clippy-profile-[a-f0-9]{32}$' -and
        (Split-Path $run -Parent) -eq (Resolve-Path $env:TEMP).Path -and (Resolve-Path -LiteralPath $run).Path -eq $run) {
        Remove-Item -LiteralPath $run -Recurse -Force
    }
}
