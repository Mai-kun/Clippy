#!/usr/bin/env bash
# Bash 5+, Linux procfs. Usage: bash watch-clippy-linux.sh PID SECONDS OUT.csv
# CPU is % of all online logical CPUs. RSS and anonymous RSS are estimates
# from /proc/PID/status. IO includes every descriptor of the process, but
# read_bytes/write_bytes count storage IO attributed by the kernel. Neither
# includes ffmpeg or other children. Empty cells indicate unavailable data.
set -euo pipefail
export LC_ALL=C
if [[ $# != 3 || ! $1 =~ ^[1-9][0-9]*$ || ! $2 =~ ^[1-9][0-9]*$ ]]; then
    echo "Usage: bash $0 PID SECONDS OUT.csv" >&2
    exit 2
fi
root=/proc/$1
[[ -r $root/stat ]] || { echo "Cannot read $root/stat" >&2; exit 1; }
hz=$(getconf CLK_TCK)
cores=$(getconf _NPROCESSORS_ONLN)

# One persistent awk process. Send the task list anew so threads starting
# and exiting during capture cannot cause negative context switch deltas.
{
    for ((i=0; i<=$2; i++)); do
        [[ -r $root/stat ]] || break
        read -r uptime _ < /proc/uptime
        echo "$EPOCHREALTIME" "$uptime" "$root"/task/*/status
        if ((i < $2)); then sleep 1; fi
    done
} | awk -v root="$root" -v hz="$hz" -v cores="$cores" '
function fields(file, result,    line, v) {
    delete result
    while ((getline line < file) > 0) {
        split(line, v)
        result[v[1]] = v[2]
    }
    close(file)
}
function rate(value, key,    delta) {
    delta = (key in prev && value != "" && prev[key] != "") ? (value - prev[key]) / dt : ""
    prev[key] = value
    return delta
}
BEGIN {
    OFS = ","
    OFMT = "%.6f"
    print "unix_s,t,dt,cores,cpu_pct,user_pct,kernel_pct,switches_s,minor_faults_s,major_faults_s,virtual_mib,rss_mib,anon_mib,threads,rchar_s,wchar_s,read_ops_s,write_ops_s,storage_read_bytes_s,storage_write_bytes_s"
}
{
    file = root "/stat"
    if ((getline line < file) <= 0) exit
    close(file)
    # comm can contain spaces and closing parentheses. s[1] is stat field 3.
    sub(/^.*\) /, "", line)
    split(line, s)
    if (NR == 1) { start = s[20]; t0 = $2 }
    if (s[20] != start || s[1] == "Z") exit
    dt = $2 - last
    last = $2
    fields(root "/status", mem)
    if (!("VmRSS:" in mem)) exit
    fields(root "/io", io)
    switches = matched = 0
    for (i = 3; i <= NF; ++i) {
        fields($i, thread)
        if (!("voluntary_ctxt_switches:" in thread)) continue
        n = thread["voluntary_ctxt_switches:"] + thread["nonvoluntary_ctxt_switches:"]
        if (seen[$i] == NR - 1 && NR > 1 && n >= previous[$i]) {
            switches += n - previous[$i]
            matched++
        }
        seen[$i] = NR
        previous[$i] = n
    }
    user = rate(s[12], "user") * 100 / hz / cores
    kernel = rate(s[13], "kernel") * 100 / hz / cores
    minor = rate(s[8], "minor")
    major = rate(s[10], "major")
    if (NR > 1) printf "%s,", $1
    # IO counters need an initial sample just like CPU and faults.
    for (key in io) io[key] = rate(io[key], key)
    if (NR > 1) {
        print $2-t0, dt, cores, user+kernel, user, kernel, (matched ? switches/dt : ""), minor, major, \
            mem["VmSize:"]/1024, mem["VmRSS:"]/1024, mem["RssAnon:"]/1024, s[18], \
            io["rchar:"], io["wchar:"], io["syscr:"], io["syscw:"], io["read_bytes:"], io["write_bytes:"]
        fflush()
    }
}' > "$3"
