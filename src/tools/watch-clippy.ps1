# Windows x64 only. Samples one live PID without touching its config, windows or hotkeys.
#   pwsh -File watch-clippy.ps1 -ProcId 1234 -Seconds 120 -Out capture.csv -ThreadCsv threads.csv
# -ProcId 0 collects system counters only. A sidecar capture.summary.csv uses nearest-rank
# percentiles of interval samples. Empty cells mean unavailable. All *_mb are MiB (2^20 bytes).
# CPU percentages are fractions of all logical CPUs. switches_s counts threads visible at
# interval end, a lower bound when threads exit. I/O includes pipes and devices, not just disk.
# GPU utilization is the busiest physical engine of each type, summed across PID contexts
# before taking that maximum. all_* includes DWM and other apps. Board counters are sampled
# separately by one persistent nvidia-smi on adapter -GpuIndex (which need not be WDDM GPU 0).
param(
    [Parameter(Mandatory)][ValidateRange(0,2147483647)][int]$ProcId,
    [Parameter(Mandatory)][ValidateRange(1,86400)][int]$Seconds,
    [Parameter(Mandatory)][string]$Out,
    [ValidateRange(100,60000)][int]$IntervalMs = 1000,
    [string]$ThreadCsv,
    [switch]$NoGpu,
    [switch]$NoNvidia,
    [int]$GpuIndex = 0
)
$ErrorActionPreference = 'Stop'
if ([IntPtr]::Size -ne 8 -or $env:OS -ne 'Windows_NT') { throw 'Use 64-bit PowerShell on Windows.' }
$Out = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Out)
$summary = [IO.Path]::ChangeExtension($Out,'summary.csv')
if ($ThreadCsv) {
    $ThreadCsv = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ThreadCsv)
    if ($ThreadCsv -eq $Out -or $ThreadCsv -eq $summary) { throw 'Choose distinct CSV paths.' }
}

# One process-table query replaces WMI and hundreds of per-thread queries. Keep the GPU
# query open too: expanding a fresh Get-Counter wildcard on every tick can take seconds.
if (-not ('ClippySampler' -as [type])) {
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

public sealed class ClippySampler : IDisposable {
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int kind, IntPtr table, int size, out int used);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern IntPtr OpenThread(int rights, bool inherit, int id);
    [DllImport("kernel32.dll")] static extern int GetThreadDescription(IntPtr thread, out IntPtr name);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref Input data);
    [StructLayout(LayoutKind.Sequential)] struct Input { public uint size, tick; }

    [DllImport("pdh.dll")] static extern int PdhOpenQueryW(IntPtr source, IntPtr data, out IntPtr query);
    [DllImport("pdh.dll", CharSet=CharSet.Unicode)] static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr data, out IntPtr counter);
    [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern int PdhGetFormattedCounterArrayW(IntPtr counter, int format, ref int size, out int count, IntPtr values);
    [DllImport("pdh.dll")] static extern int PdhCloseQuery(IntPtr query);
    [StructLayout(LayoutKind.Sequential)] struct Item { public IntPtr name; public int status; public double value; }

    readonly int cores = Environment.ProcessorCount;
    readonly Process monitor = Process.GetCurrentProcess();
    readonly HashSet<int> dwm = new HashSet<int>();
    readonly IntPtr[] counters = new IntPtr[3];
    IntPtr query, table, items;
    int tableSize, itemSize;
    long idle, kernel, user, monitorTime, childTime, tick, created;
    long[] previous;
    struct ThreadTime { public long start, user, kernel; public uint switches; public string name; }
    Dictionary<int,ThreadTime> threads = new Dictionary<int,ThreadTime>();
    StreamWriter threadWriter;
    Process smi;
    volatile string[] board;
    static readonly string[] boardKeys = {"board_gpu_pct","enc_pct","gpu_mem_mb","power_w","pstate","clock_mhz","mem_clock_mhz","temp_c"};
    static readonly string[] engines = {"3d","copy","encode","decode","compute","processing","other"};
    static readonly string[] groups = {"gpu_","dwm_","all_"};
    const double MiB = 1048576;
    static readonly CultureInfo inv = CultureInfo.InvariantCulture;

    public void Start(int pid, bool gpu, string nvidia, int index, int ms, string details) {
        targetId = pid;
        if (!String.IsNullOrEmpty(details)) {
            threadWriter = new StreamWriter(details);
            threadWriter.WriteLine("utc,t,tid,user_pct,kernel_pct,switches_s,state,wait_reason,name");
        }
        foreach (Process p in Process.GetProcessesByName("dwm")) { dwm.Add(p.Id); p.Dispose(); }
        if (gpu && PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out query) == 0) {
            string[] paths = {@"\GPU Engine(*)\Utilization Percentage", @"\GPU Process Memory(*)\Dedicated Usage", @"\GPU Process Memory(*)\Shared Usage"};
            for (int i=0;i<paths.Length;i++) PdhAddEnglishCounterW(query, paths[i], IntPtr.Zero, out counters[i]);
        }
        if (!String.IsNullOrEmpty(nvidia)) {
            smi = new Process();
            smi.StartInfo = new ProcessStartInfo(nvidia, "-i " + index +
                " --query-gpu=utilization.gpu,utilization.encoder,memory.used,power.draw,pstate,clocks.gr,clocks.mem,temperature.gpu --format=csv,noheader,nounits -lms " + ms) {
                UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true
            };
            smi.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e) {
                if (e.Data == null) return;
                var fields = e.Data.Split(',');
                if (fields.Length == boardKeys.Length) board = fields;
            };
            smi.Start();
            smi.BeginOutputReadLine();
        }
    }
    int targetId;

    static string Name(int tid) {
        IntPtr h = OpenThread(0x800,false,tid);
        if (h == IntPtr.Zero) return "";
        try {
            IntPtr p;
            if (GetThreadDescription(h,out p) < 0 || p == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringUni(p).Replace('"',' ').Replace('\n',' ').Replace('\r',' '); }
            finally { LocalFree(p); }
        } finally { CloseHandle(h); }
    }

    IntPtr FindProcess() {
        int needed, status;
        while ((status = NtQuerySystemInformation(5,table,tableSize,out needed)) != 0) {
            if ((uint)status != 0xc0000004) throw new InvalidOperationException("Process table status " + status);
            tableSize = needed + 524288;
            table = Marshal.ReAllocHGlobal(table,(IntPtr)tableSize);
        }
        // SYSTEM_PROCESS_INFORMATION, Windows x64. Threads are inline after the 256-byte record.
        for (int offset=0;offset+256<=needed;) {
            IntPtr p = table + offset;
            if (Marshal.ReadInt64(p,80) == targetId) {
                long start = Marshal.ReadInt64(p,32);
                if (created != 0 && start != created) return IntPtr.Zero;
                created = start;
                return p;
            }
            int next = Marshal.ReadInt32(p);
            if (next <= 0) break;
            offset += next;
        }
        return IntPtr.Zero;
    }

    void ProcessData(IntPtr p, Dictionary<string,double> row, string utc, double t, double dt) {
        int count = Marshal.ReadInt32(p,4);
        row["threads"] = count;
        row["handles"] = Marshal.ReadInt32(p,96);
        row["ws_mb"] = Marshal.ReadInt64(p,144)/MiB;
        row["private_ws_mb"] = Marshal.ReadInt64(p,8)/MiB;
        row["private_mb"] = Marshal.ReadInt64(p,200)/MiB;
        row["virtual_mb"] = Marshal.ReadInt64(p,120)/MiB;
        long[] now = {Marshal.ReadInt64(p,40),Marshal.ReadInt64(p,48),(uint)Marshal.ReadInt32(p,128),(uint)Marshal.ReadInt32(p,16),
            Marshal.ReadInt64(p,208),Marshal.ReadInt64(p,216),Marshal.ReadInt64(p,224),Marshal.ReadInt64(p,232),Marshal.ReadInt64(p,240)};
        row["read_mb"] = now[7]/MiB;
        row["write_mb"] = now[8]/MiB;
        row["cpu_s"] = (now[0]+now[1])/1e7;
        double scale = 100.0 / (dt * 1e7 * cores);
        if (previous != null) {
            row["user_pct"] = (now[0]-previous[0])*scale;
            row["kernel_pct"] = (now[1]-previous[1])*scale;
            row["cpu_pct"] = row["user_pct"]+row["kernel_pct"];
            row["faults_s"] = (uint)(now[2]-previous[2])/dt;
            row["hard_faults_s"] = (uint)(now[3]-previous[3])/dt;
            string[] keys={"read_ops_s","write_ops_s","other_ops_s","read_bytes_s","write_bytes_s"};
            for(int i=0;i<keys.Length;i++) row[keys[i]]=(now[4+i]-previous[4+i])/dt;
        }
        previous = now;
        long switches = 0;
        var current = new Dictionary<int,ThreadTime>(count);
        for (int i=0;i<count;i++) {
            // SYSTEM_THREAD_INFORMATION. Check creation time too, since thread IDs can be reused.
            IntPtr a = p + 256 + i*80;
            int id = Marshal.ReadInt32(a,48);
            var th = new ThreadTime { kernel=Marshal.ReadInt64(a),user=Marshal.ReadInt64(a,8),start=Marshal.ReadInt64(a,16),switches=(uint)Marshal.ReadInt32(a,64) };
            ThreadTime last;
            if (!threads.TryGetValue(id,out last) || last.start != th.start) last = new ThreadTime();
            uint delta = th.switches-last.switches;
            switches += delta;
            if (threadWriter != null && tick != 0) {
                th.name = last.name ?? Name(id);
                threadWriter.WriteLine(String.Format(inv, "{0},{1:F4},{2},{3:F6},{4:F6},{5:F3},{6},{7},\"{8}\"",
                    utc,t,id,(th.user-last.user)*scale,(th.kernel-last.kernel)*scale,delta/dt,Marshal.ReadInt32(a,68),Marshal.ReadInt32(a,72),th.name));
            }
            current[id] = th;
        }
        if (threadWriter != null) threadWriter.Flush();
        threads = current;
        row["switches_s"] = switches/dt;
    }

    void Gpu(Dictionary<string,double> row) {
        foreach (var group in groups) foreach(var type in engines) row[group+type+"_pct"] = double.NaN;
        row["dedicated_mb"] = row["shared_mb"] = double.NaN;
        if(query==IntPtr.Zero || PdhCollectQueryData(query)!=0) return;
        var sums = new Dictionary<string,double>();
        int stride = Marshal.SizeOf(typeof(Item));
        for (int c=0;c<counters.Length;c++) {
            if(counters[c]==IntPtr.Zero) continue;
            int count, size=itemSize;
            int status=PdhGetFormattedCounterArrayW(counters[c],0x200,ref size,out count,items);
            if((uint)status==0x800007d2) { // PDH_MORE_DATA
                itemSize = size+65536;
                items = Marshal.ReAllocHGlobal(items,(IntPtr)itemSize);
                size=itemSize;
                status=PdhGetFormattedCounterArrayW(counters[c],0x200,ref size,out count,items);
            }
            if(status!=0) continue;
            double memory=double.NaN;
            for(int i=0;i<count;i++) {
                Item item=(Item)Marshal.PtrToStructure(items+i*stride,typeof(Item));
                if ((item.status!=0 && item.status!=1) || item.value<0 || double.IsNaN(item.value)) continue;
                string name=Marshal.PtrToStringUni(item.name);
                if(name==null || !name.StartsWith("pid_",StringComparison.OrdinalIgnoreCase)) continue;
                int split=name.IndexOf('_',4), pid;
                if(split<=4 || !int.TryParse(name.Substring(4,split-4),out pid)) continue;
                if(c!=0) {
                    if(pid==targetId && targetId!=0)
                        memory=double.IsNaN(memory) ? item.value : memory+item.value;
                    continue;
                }
                string engine=name.Substring(split);
                int pos=engine.IndexOf("_engtype_");
                if(pos<0) continue;
                string kind=engine.Substring(pos+9).ToLowerInvariant();
                string type=kind=="3d"?"3d":kind.StartsWith("copy")?"copy":kind.StartsWith("videoencode")?"encode":
                    kind.StartsWith("videodecode")?"decode":kind.StartsWith("compute")?"compute":kind.StartsWith("videoprocess")?"processing":"other";
                foreach (string group in groups) {
                    if (group=="gpu_" && (pid!=targetId || targetId==0)) continue;
                    if (group=="dwm_" && !dwm.Contains(pid)) continue;
                    // Report zero only for engine classes PDH actually exposed for this group.
                    string metric=group+type+"_pct";
                    if(double.IsNaN(row[metric])) row[metric]=0;
                    if(item.value==0) continue;
                    string key=group+engine.Substring(0,pos);
                    double sum;
                    sums.TryGetValue(key,out sum);
                    sums[key]=sum+=item.value;
                    if(row[metric]<sum) row[metric]=sum;
                }
            }
            if(c!=0) row[c==1?"dedicated_mb":"shared_mb"]=memory/MiB;
        }
    }

    public Dictionary<string,double> Next(double t, string utc) {
        var row=new Dictionary<string,double>();
        IntPtr p=targetId==0 ? IntPtr.Zero : FindProcess();
        if(targetId!=0 && p==IntPtr.Zero) return null;
        long now=Stopwatch.GetTimestamp();
        double dt=(now-tick)/(double)Stopwatch.Frequency;
        row["t"]=t; row["dt"]=dt; row["proc_id"]=targetId; row["cores"]=cores;
        if(targetId!=0) ProcessData(p,row,utc,t,dt);
        long i,k,u;
        row["host_cpu_pct"]=double.NaN;
        if(GetSystemTimes(out i,out k,out u)) {
            long total=k-kernel+u-user;
            if(total>0) row["host_cpu_pct"]=100.0*(total-i+idle)/total;
            kernel=k; user=u; idle=i;
        }
        var input=new Input { size=8 };
        row["idle_ms"]=GetLastInputInfo(ref input) ? (double)((uint)Environment.TickCount-input.tick) : double.NaN;
        Gpu(row);
        double scale=100.0/(dt*1e7*cores);
        string[] fields=null;
        row["smi_cpu_pct"]=double.NaN;
        if(smi!=null && !smi.HasExited) {
            fields=board;
            long child=smi.TotalProcessorTime.Ticks;
            row["smi_cpu_pct"]=(child-childTime)*scale;
            childTime=child;
        }
        for(int j=0;j<boardKeys.Length;j++) {
            double value;
            row[boardKeys[j]]=fields!=null && double.TryParse(fields[j].Trim().TrimStart('P'), NumberStyles.Float,inv,out value) ? value : double.NaN;
        }
        long cpu=monitor.TotalProcessorTime.Ticks;
        row["monitor_cpu_pct"]=(cpu-monitorTime)*scale;
        monitorTime=cpu;
        tick=now;
        return row;
    }

    public void Dispose() {
        if(smi!=null) {
            try { if(!smi.HasExited) smi.Kill(); smi.WaitForExit(); } catch(InvalidOperationException) {}
            smi.Dispose();
        }
        if(threadWriter!=null) threadWriter.Dispose();
        monitor.Dispose();
        if(query!=IntPtr.Zero) PdhCloseQuery(query);
        Marshal.FreeHGlobal(items);
        Marshal.FreeHGlobal(table);
    }
}
"@
}

$collector = [ClippySampler]::new()
$rows = [Collections.Generic.List[object]]::new()
$inv = [Globalization.CultureInfo]::InvariantCulture
$csv = [IO.StreamWriter]::new($Out, $false)
$csv.AutoFlush = $true
try {
    $smi = if (!$NoGpu -and !$NoNvidia) { (Get-Command nvidia-smi.exe -ErrorAction SilentlyContinue).Source }
    $collector.Start($ProcId, !$NoGpu, $smi, $GpuIndex, $IntervalMs, $ThreadCsv)
    if ($null -eq $collector.Next(0,'')) { throw "PID $ProcId not found." }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $deadline = $Seconds*1000
    $next = [Math]::Min($IntervalMs,$deadline)
    while ($true) {
        $wait = [int]($next - $clock.Elapsed.TotalMilliseconds)
        if ($wait -gt 0) { [Threading.Thread]::Sleep($wait) }
        $utc = [DateTime]::UtcNow.ToString('o')
        $row = $collector.Next($clock.Elapsed.TotalSeconds,$utc)
        if ($null -eq $row) { Write-Warning "PID $ProcId exited."; break }
        if (!$rows.Count) { $csv.WriteLine('utc,' + ($row.Keys -join ',')) }
        $rows.Add($row)
        $values = foreach ($v in $row.Values) { if ([double]::IsNaN($v)) { '' } else { $v.ToString('0.######',$inv) } }
        $csv.WriteLine($utc + ',' + ($values -join ','))
        if ($next -ge $deadline -or $clock.ElapsedMilliseconds -ge $deadline) { break }
        do { $next += $IntervalMs } while ($next -lt $clock.ElapsedMilliseconds)
        $next = [Math]::Min($next,$deadline)
    }
} finally {
    $collector.Dispose()
    $csv.Dispose()
}

if (!$rows.Count) { throw 'No complete samples.' }
$stats = foreach ($key in $rows[0].Keys) {
    if ($key -in 't','proc_id','cores') { continue }
    [double[]]$data = foreach ($row in $rows) {
        $value = $row[$key]
        if (![double]::IsNaN($value)) { $value }
    }
    if (!$data.Count) { continue }
    [Array]::Sort($data)
    $n = $data.Count
    $numbers = @($data[0], ($data | Measure-Object -Average).Average,
        $data[[Math]::Ceiling(0.50*$n)-1], $data[[Math]::Ceiling(0.95*$n)-1], $data[[Math]::Ceiling(0.99*$n)-1], $data[-1])
    $fields = foreach ($v in $numbers) { $v.ToString('0.######',$inv) }
    "$key," + ($fields -join ',') + ",$n"
}
@('metric,min,mean,p50,p95,p99,max,n') + $stats | Set-Content -LiteralPath $summary -Encoding utf8
