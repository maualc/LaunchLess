#!/usr/bin/env bash
set -euo pipefail

# Linux performance benchmark: cold startup time, resident memory (RSS), and CPU usage.
binary="${1:-src/LaunchLess.App.Avalonia/bin/Release/net10.0/LaunchLess.App.Avalonia}"
duration="${2:-8}"

if [[ ! -x "$binary" ]]; then
    printf 'Executable not found or not executable: %s\n' "$binary" >&2
    exit 1
fi

start_ns=$(date +%s%N)
"$binary" --desktop &
pid=$!
trap 'kill "$pid" 2>/dev/null || true' EXIT

sleep 2
boot_ms=$(( ($(date +%s%N) - start_ns) / 1000000 ))
rss_kib=$(awk '/^VmRSS:/ {print $2}' "/proc/$pid/status" 2>/dev/null || echo 0)
cpu_1=$(awk '{print $14+$15}' "/proc/$pid/stat" 2>/dev/null || echo 0)

sleep "$duration"
rss_idle_kib=$(awk '/^VmRSS:/ {print $2}' "/proc/$pid/status" 2>/dev/null || echo 0)
cpu_2=$(awk '{print $14+$15}' "/proc/$pid/stat" 2>/dev/null || echo 0)
clk_tck=$(getconf CLK_TCK 2>/dev/null || echo 100)
cpu_delta=$(( cpu_2 - cpu_1 ))
cpu_pct=$(awk -v d="$cpu_delta" -v t="$clk_tck" -v s="$duration" 'BEGIN { printf "%.2f", (d / t / s) * 100 }')

printf 'LaunchLess Linux Performance Benchmark\n'
printf '  Binary:       %s\n' "$binary"
printf '  Startup probe:%d ms\n' "$boot_ms"
printf '  RSS (boot):   %.1f MiB\n' "$(awk -v k="$rss_kib" 'BEGIN { print k / 1024 }')"
printf '  RSS (idle):   %.1f MiB\n' "$(awk -v k="$rss_idle_kib" 'BEGIN { print k / 1024 }')"
printf '  CPU (idle):   %s%%\n' "$cpu_pct"
