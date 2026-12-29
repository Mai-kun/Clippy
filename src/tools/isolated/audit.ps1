# Read-only. Run from a non-elevated, 64-bit shell.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$os = Get-CimInstance Win32_OperatingSystem
$feature = Get-CimInstance Win32_OptionalFeature -Filter "Name='Containers-DisposableClientVM'"
[ordered]@{
    windows = $os.Caption
    version = $os.Version
    virtualizationFirmware = (Get-CimInstance Win32_Processor).VirtualizationFirmwareEnabled
    hypervisor = (Get-CimInstance Win32_ComputerSystem).HypervisorPresent
    sandboxFeature = ($feature.InstallState -eq 1)
    sandboxClient = (Get-AppxPackage MicrosoftWindows.WindowsSandbox).Version
    wsb = [bool](Get-Command wsb.exe -CommandType Application -ErrorAction SilentlyContinue)
    adapters = @(Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion,CurrentRefreshRate)
    devices = @(Get-PnpDevice -PresentOnly -Class Display,Monitor | Select-Object Class,FriendlyName,Status)
    screens = @([Windows.Forms.Screen]::AllScreens | Select-Object DeviceName,Primary,@{n='bounds';e={$_.Bounds.ToString()}})
} | ConvertTo-Json -Depth 4
