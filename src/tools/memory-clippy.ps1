# One x64 Windows address-space snapshot, meant for warmup, steady state or post-export.
# VirtualQueryEx reports runs of pages, not heap objects. The walk is not atomic.
# Sum va_mib only. Process-wide counters repeat on each row and are sampled after the walk.
# MEM_COMMIT includes mapped files and images. Private commit and resident WS overlap.
param(
    [Parameter(Mandatory)][ValidateRange(1,2147483647)][int]$ProcId,
    [Parameter(Mandatory)][string]$Out
)
$ErrorActionPreference = 'Stop'
if (-not [Environment]::Is64BitProcess -or [Environment]::OSVersion.Platform -ne 'Win32NT') {
    throw 'Run this script under 64-bit PowerShell on Windows.'
}

if (-not ('ClippyAddressSpace' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

public static class ClippyAddressSpace
{
    [StructLayout(LayoutKind.Sequential)]
    struct Region
    {
        public long BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public long RegionSize;
        public uint State, Protect, Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Counters
    {
        public uint Size, PageFaultCount;
        public long PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool, PeakNonPagedPool,
            NonPagedPool, Pagefile, PeakPagefile, PrivateUsage;
    }

    [DllImport("kernel32.dll", SetLastError=true)]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern long VirtualQueryEx(SafeProcessHandle process, long address, out Region region, long length);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, out Counters counters, uint size);

    public sealed class Group
    {
        public string State, Type;
        public long Bytes, Largest, Regions;
    }

    public static IEnumerable<Group> Read(int pid, out Counters counters)
    {
        using (var process = OpenProcess(0x0400, false, pid)) // PROCESS_QUERY_INFORMATION only
        {
            if (process.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var groups = new Dictionary<uint, Group>();
            var size = Marshal.SizeOf(typeof(Region));
            long cursor = 0;
            while (true)
            {
                Region region;
                if (VirtualQueryEx(process, cursor, out region, size) == 0)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 87 && cursor > 0) break; // Beyond the last user address.
                    throw new Win32Exception(error);
                }
                long next = region.BaseAddress + region.RegionSize;
                if (next <= cursor) throw new InvalidOperationException("Invalid region size");
                long bytes = next - cursor;
                cursor = next;
                if (region.State == 0x10000) continue; // MEM_FREE

                uint key = region.State | region.Type;
                Group g;
                if (!groups.TryGetValue(key, out g))
                {
                    g = new Group();
                    g.State = region.State == 0x1000 ? "commit" : "reserve";
                    g.Type = region.Type == 0x20000 ? "private" : region.Type == 0x40000 ? "mapped"
                        : region.Type == 0x1000000 ? "image" : "untyped";
                    groups.Add(key, g);
                }
                g.Bytes += bytes;
                g.Largest = Math.Max(g.Largest, bytes);
                g.Regions++;
            }
            if (!K32GetProcessMemoryInfo(process, out counters, (uint)Marshal.SizeOf(typeof(Counters))))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return groups.Values;
        }
    }
}
'@
}

$counters = New-Object ClippyAddressSpace+Counters
$groups = [ClippyAddressSpace]::Read($ProcId, [ref]$counters)
$utc = [DateTime]::UtcNow.ToString('o')
$groups | Sort-Object State, Type | ForEach-Object {
    [pscustomobject]@{
        utc = $utc
        proc_id = $ProcId
        state = $_.State
        type = $_.Type
        regions = $_.Regions
        va_mib = $_.Bytes / 1MB
        largest_region_mib = $_.Largest / 1MB
        process_private_commit_mib = $counters.PrivateUsage / 1MB
        process_ws_mib = $counters.WorkingSet / 1MB
        process_peak_ws_mib = $counters.PeakWorkingSet / 1MB
        process_page_faults_total = $counters.PageFaultCount
    }
} | Export-Csv -LiteralPath $Out -Encoding UTF8
