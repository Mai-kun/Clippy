# Snapshot thread identities before/after a watch-clippy.ps1 -ThreadCsv run.
# Run in 64-bit PowerShell. No administrator rights or system-wide trace required.
# Join by PID and TID within a run. Reused TIDs can be spotted by comparing created_utc.
# start_module identifies the thread entry point. It cannot attribute sampled CPU time
# inside a driver, shared worker or timer callback. CPU totals are since thread creation.
param(
    [Parameter(Mandatory)][int]$ProcId,
    [Parameter(Mandatory)][string]$Out
)

$ErrorActionPreference = 'Stop'
if (-not [Environment]::Is64BitProcess) { throw 'Use 64-bit PowerShell.' }
if (-not ('ClippyThreadIdentity' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class ClippyThreadIdentity {
    [DllImport("kernel32.dll")] public static extern IntPtr OpenThread(uint rights, bool inherit, int id);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr thread);
    [DllImport("kernel32.dll")] public static extern int GetProcessIdOfThread(IntPtr thread);
    [DllImport("kernel32.dll")] public static extern bool GetThreadTimes(IntPtr thread,
        out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern int GetThreadDescription(IntPtr thread, out IntPtr name);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr address);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationThread(IntPtr thread,
        int infoClass, out IntPtr address, int size, IntPtr returned);

    public static string Description(IntPtr handle) {
        IntPtr name;
        if (GetThreadDescription(handle, out name) < 0) return null;
        try { return Marshal.PtrToStringUni(name); }
        finally { LocalFree(name); }
    }

    public static long Start(IntPtr handle) {
        // ThreadQuerySetWin32StartAddress. Leave the field blank if unavailable.
        IntPtr address;
        return NtQueryInformationThread(handle, 9, out address, IntPtr.Size, IntPtr.Zero) == 0
            ? address.ToInt64() : 0;
    }
}
'@
}

$target = Get-Process -Id $ProcId
if ($target.ProcessName -ne 'Clippy') { throw 'The target process is not Clippy.' }
$modules = $target.Modules
$rows = foreach ($thread in $target.Threads) {
    $handle = [ClippyThreadIdentity]::OpenThread(0x40, $false, $thread.Id) # THREAD_QUERY_INFORMATION
    if ($handle -eq [IntPtr]::Zero) { continue } # the thread may already have exited
    try {
        if ([ClippyThreadIdentity]::GetProcessIdOfThread($handle) -ne $ProcId) { continue }
        [long]$created = [long]$exited = [long]$kernel = [long]$user = 0
        if (-not [ClippyThreadIdentity]::GetThreadTimes($handle, [ref]$created, [ref]$exited,
            [ref]$kernel, [ref]$user)) { continue }
        $address = [ClippyThreadIdentity]::Start($handle)
        $entry = $null
        foreach ($module in $modules) {
            $offset = $address - $module.BaseAddress.ToInt64()
            if ($offset -ge 0 -and $offset -lt $module.ModuleMemorySize) {
                $entry = $module.ModuleName
                break
            }
        }
        [pscustomobject]@{
            utc = [DateTime]::UtcNow.ToString('o')
            pid = $ProcId
            tid = $thread.Id
            created_utc = [DateTime]::FromFileTimeUtc($created).ToString('o')
            description = [ClippyThreadIdentity]::Description($handle)
            start_module = $entry
            user_ms = $user / 10000.0
            kernel_ms = $kernel / 10000.0
        }
    } finally { [void][ClippyThreadIdentity]::CloseHandle($handle) }
}
if (-not $rows) { throw 'No readable Clippy threads.' }
$rows | Export-Csv -LiteralPath $Out -Encoding utf8
