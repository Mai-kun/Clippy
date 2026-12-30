# Windows PowerShell 5.1 in a fresh Sandbox only. No desktop connection required.
param([switch]$UpgradeOnly)

$ErrorActionPreference = 'Stop'
if ($PSScriptRoot -ne 'C:\ClippyInput' -or !(Test-Path C:\ClippyResults) -or
    !([Security.Principal.WindowsIdentity]::GetCurrent().IsSystem -or $env:USERNAME -eq 'WDAGUtilityAccount')) {
    throw 'Expected the isolated guest mappings and Sandbox account'
}

$out = 'C:\ClippyResults'
$work = (New-Item -ItemType Directory C:\ClippyTest).FullName
Set-Location $work
$env:TEMP = $env:TMP = (New-Item -ItemType Directory temp).FullName
Copy-Item C:\ClippyInput\* $work
$r = [ordered]@{
    session = (Get-Process -Id $PID).SessionId
    complete = $false
    failed = @()
    unsupported = @('minimized client', 'live menu navigation, theme and hotkey input', 'physical GPU performance')
    encoder = @{}
}

function Invoke-Probe([string]$name, [string]$arguments, [string]$exe = "$work\Clippy.exe", [int]$expectedExit = 0) {
    $p = Start-Process -WindowStyle Hidden -FilePath $exe -ArgumentList $arguments -PassThru `
        -RedirectStandardOutput "$out\$name.log" -RedirectStandardError "$out\$name.err"
    # Keep a process handle open before waiting. Windows PowerShell 5.1 can
    # otherwise lose the exit code of a redirected Start-Process child.
    $null = $p.Handle
    if (!$p.WaitForExit(120000)) { $p.Kill(); throw "Timeout in $name" }
    $p.WaitForExit()
    if ($null -eq $p.ExitCode) { throw "Missing exit code for $name" }
    $r[$name] = $p.ExitCode
    if ($p.ExitCode -ne $expectedExit) { $r.failed += $name }
}

function Invoke-UpgradeRehearsal {
    $r.scope = 'silent installer binary replacement only'
    $r.unsupported = @()
    $app = 'C:\Installed'
    $exe = "$app\Clippy.exe"
    $config = "$app\config.json"
    $clip = "$app\clips\renamed-highlight.mp4"
    $savedClip = "$app\clips\clip_2026-01-01_01-01-01.mp4"
    $monitor = '\\?\DISPLAY#QUALIFICATION#EXPLICIT'
    $silent = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS /DIR=$app"
    Invoke-Probe install "$silent /TASKS=!autostart,!desktopicon /LOG=$out\install.txt" "$work\setup.exe"
    if ($r.install -or !(Test-Path "$app\unins000.exe")) { throw 'Baseline install failed' }
    $r.previousVersion = (Get-Item $exe).VersionInfo.FileVersion
    $r.previousHash = (Get-FileHash $exe).Hash
    $candidate = (Get-FileHash "$work\Clippy.exe").Hash
    if ($candidate -eq $r.previousHash) { throw 'Baseline already contains the candidate executable' }

    # v1.20 settings without AudioMode or TrayMenuIcons. Both clips are byte sentinels.
    @{
        BufferStorageMode='hybrid'; ShortClipHotkey='F6'; LongClipHotkey='F7'
        WindowsMonitor=$monitor
        VideoFrameRate=30; VideoResolution='900p'; VideoCodec='hevc'; TrayTheme='light'
        RecordMicrophone=$true; IgnoreDiscord=$true; MicrophoneDevice='default'; AudioDevice='default'
        VideoBitrateMbps=20; CheckForUpdates=$false; NotificationType='none'
        PlaySoundNotification=$false; OutputFolder='clips'
    } | ConvertTo-Json | Set-Content $config -Encoding Ascii
    $null = New-Item -ItemType Directory "$app\clips" -Force
    'test-owned clip sentinel' | Set-Content $clip -Encoding Ascii
    'test-owned saved clip' | Set-Content $savedClip -Encoding Ascii
    $savedHash = (Get-FileHash $savedClip).Hash
    $configHash = (Get-FileHash $config).Hash
    $clipHash = (Get-FileHash $clip).Hash

    Invoke-Probe upgrade "$silent /LOG=$out\upgrade.txt" "$work\upgrade.exe"
    if ($r.upgrade) { throw 'Upgrade installer failed' }
    $r.version = (Get-Item $exe).VersionInfo.FileVersion
    $r.installedHash = (Get-FileHash $exe).Hash
    if ($r.installedHash -ne $candidate) { throw 'Unexpected executable after upgrade' }
    foreach ($file in 'clippy_nvenc.dll','config.example.json') {
        if ((Get-FileHash "$app\$file").Hash -ne (Get-FileHash "$work\$file").Hash) {
            throw "Unexpected $file after upgrade"
        }
    }

    # Program.cs rejects this duration after reading config, before platform.RunVideo.
    Invoke-Probe configRead '--record 1801' $exe 1
    if (!(Select-String -Quiet -SimpleMatch 'At 20 Mbit/s it can be 1500 seconds long at most.' -Path "$out\configRead.err")) {
        throw 'Candidate did not read the configured bitrate'
    }
    $settings = Get-Content $config -Raw | ConvertFrom-Json
    $r.storage = $settings.BufferStorageMode
    $r.hotkeys = @($settings.ShortClipHotkey, $settings.LongClipHotkey)
    if ($r.storage -ne 'hybrid' -or ($r.hotkeys -join ',') -ne 'F6,F7') { throw 'Changed replay settings' }
    $r.configPreserved = (Get-FileHash $config).Hash -eq $configHash
    $r.clipPreserved = (Get-FileHash $clip).Hash -eq $clipHash
    $r.savedClipPreserved = (Get-FileHash $savedClip).Hash -eq $savedHash
    $r.monitorPreserved = $settings.WindowsMonitor -ceq $monitor
    if (!$r.savedClipPreserved -or !$r.monitorPreserved) { throw 'Upgrade changed monitor or saved clip' }
    if (!$r.configPreserved -or !$r.clipPreserved) { throw 'Upgrade changed user data' }

    Invoke-Probe uninstall "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=$out\uninstall.txt" "$app\unins000.exe"
    if ((Test-Path $exe) -or (Get-FileHash $config).Hash -ne $configHash -or
            (Get-FileHash $clip).Hash -ne $clipHash -or (Get-FileHash $savedClip).Hash -ne $savedHash) {
        throw 'Uninstall left the recorder or changed user data'
    }
}

try {
    if ($UpgradeOnly) {
        Invoke-UpgradeRehearsal
        $r.complete = $true
        return
    }
    Add-Type -AssemblyName System.Windows.Forms,System.Drawing
    $r.screens = @([Windows.Forms.Screen]::AllScreens | ForEach-Object { $_.Bounds.ToString() })
    $r.explorer = [bool](Get-Process explorer -ErrorAction SilentlyContinue)
    $r.version = (Get-Item .\Clippy.exe).VersionInfo.FileVersion
    foreach ($test in 'config','windows') { Invoke-Probe $test "--test-$test" }
    if (Test-Path .\setup.exe) {
        $silent = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS /TASKS=!autostart,!desktopicon /DIR=C:\Installed"
        Invoke-Probe install "$silent /LOG=$out\install.txt" "$work\setup.exe"
        if (Test-Path C:\Installed\unins000.exe) {
            '{"TrayTheme":"light","CheckForUpdates":false}' | Set-Content C:\Installed\config.json -Encoding Ascii
            $before = (Get-FileHash C:\Installed\config.json).Hash
            Invoke-Probe reinstall "$silent /LOG=$out\reinstall.txt" "$work\setup.exe"
            if (!(Test-Path C:\Installed\Clippy.exe) -or (Get-FileHash C:\Installed\config.json).Hash -ne $before) {
                $r.failed += 'installer preservation'
            }
            Invoke-Probe uninstall "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=$out\uninstall.txt" C:\Installed\unins000.exe
            if (Test-Path C:\Installed\Clippy.exe) { $r.failed += 'uninstall files' }
        } else { $r.failed += 'missing uninstaller' }
    } else { $r.unsupported += 'installer not supplied' }
    $r.unsupported += 'online update and interactive restart'
    Invoke-Probe smoke '--smoke'
    $smoke = Get-Content "$out\smoke.log" -Raw
    $r.d3d11 = $smoke -match '\[ OK \] D3D11: hardware device'
    $r.loopbackStart = $smoke -match 'capture start/stop ok'
    if (!$r.explorer -or $smoke -match 'skipped:') { $r.unsupported += 'interactive taskbar' }
    Invoke-Probe nvenc '--test-nvenc-native'
    $r.nvencSessions = @(Select-String -Path "$out\nvenc.log" -Pattern 'NVENC session open' | ForEach-Object Line)

    # A guest-owned moving marker. Verify actual WGC output separately from drawing.
    $settings = @{
        OutputFolder="$work\clips"; LogsFolder="$work\logs"; CheckForUpdates=$false
        VideoEncoder='nvenc_direct'; RecordMicrophone=$false; NotificationType='none'
        PlaySoundNotification=$false; BufferStorageMode='ram_only'
    }
    $settings | ConvertTo-Json | Set-Content config.json -Encoding Ascii
    $form = New-Object Windows.Forms.Form
    try {
        $form.FormBorderStyle = 'None'
        $form.StartPosition = 'Manual'
        $form.Bounds = [Drawing.Rectangle]::new(0,0,320,240)
        $form.Show()
        foreach ($case in 'wgc','h264','hevc') {
            if ($case -eq 'wgc') { $arguments = '--capture 6' }
            else {
                $settings.VideoCodec = $case
                $settings | ConvertTo-Json | Set-Content config.json -Encoding Ascii
                $arguments = '--record 6 --audio'
            }
            $p = Start-Process -WindowStyle Hidden -FilePath "$work\Clippy.exe" -ArgumentList $arguments -PassThru `
                -RedirectStandardOutput "$out\$case.log" -RedirectStandardError "$out\$case.err"
            $null = $p.Handle
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $frames = 0
            while (!$p.HasExited -and $clock.Elapsed.TotalSeconds -lt 30) {
                $form.BackColor = [Drawing.Color]::FromArgb(239, (17*$frames % 256), 37)
                $form.Refresh()
                [Windows.Forms.Application]::DoEvents()
                $frames++
                Start-Sleep -Milliseconds 24
            }
            if (!$p.HasExited) { $p.Kill(); throw "Timeout in $case" }
            $p.WaitForExit()
            if ($null -eq $p.ExitCode) { throw "Missing exit code for $case" }
            $r[$case] = @{draws=$frames; exit=$p.ExitCode}
            if ($p.ExitCode) { $r.failed += $case }
            if ($case -eq 'wgc') {
                $greens = @(Get-ChildItem .\logs\frame-*.png -ErrorAction SilentlyContinue | ForEach-Object {
                    $bmp = [Drawing.Bitmap]::new($_.FullName)
                    try {
                        $c = $bmp.GetPixel(70,70)
                        if ($c.R -eq 239 -and $c.B -eq 37) { $c.G }
                    } finally { $bmp.Dispose() }
                } | Sort-Object -Unique)
                $r.wgc.markerValues = $greens
                if ($greens.Count -lt 2 -or $p.ExitCode) { $r.unsupported += 'changing WGC frames' }
            } else {
                $line = Select-String -Path "$out\$case.log" -Pattern '\[nvenc-direct\] NVENC session open' | Select-Object -Last 1
                $r.encoder[$case] = if ($line) { $line.Line } else { 'unverified' }
                $clip = Get-ChildItem .\clips\*.mp4 -ErrorAction SilentlyContinue | Select-Object -First 1
                $codec = if ($case -eq 'hevc') { 'HEVC' } else { 'H\.264' }
                if (!$clip -or !$clip.Length -or $p.ExitCode -or $r.encoder[$case] -notmatch "codec $codec") {
                    $r.unsupported += "$case direct MP4"
                }
                if ($clip) { Move-Item -LiteralPath $clip.FullName -Destination "$out\$case.mp4" }
            }
        }
    } finally { $form.Dispose() }
    $r.unsupported += 'decoded audio, video and live pause/resume'
    $r.complete = $true
} catch {
    $r.failed += "$_ at line $($_.InvocationInfo.ScriptLineNumber)"
} finally {
    $r | ConvertTo-Json -Depth 5 | Set-Content "$out\result.tmp" -Encoding UTF8
    Rename-Item "$out\result.tmp" result.json
}
