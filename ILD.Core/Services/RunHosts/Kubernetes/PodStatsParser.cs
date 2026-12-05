using System.Globalization;

namespace ILD.Core.Services.RunHosts.Kubernetes;

/// <summary>
/// Reads a pod's own cgroup figures, as <see cref="Script"/> prints them from inside the pod, into <see cref="ContainerStats"/>. It needs no
/// metrics-server: the pod's cgroup is mounted in the pod, on cgroup v2 as <c>cpu.stat</c> and <c>memory.current</c>, on v1 as <c>cpuacct</c> and <c>memory</c>.
/// </summary>
internal static class PodStatsParser
{
    /// <summary>
    /// Prints each source after a <c>@@name</c> line. The CPU is read twice, a second apart, because a cgroup only has a total to
    /// divide by an interval.
    /// </summary>
    public const string Script = """
        c=/sys/fs/cgroup
        if [ -f $c/cpu.stat ]; then v=2; else v=1; fi
        echo "@@version"; echo $v
        cpu() { if [ $v = 2 ]; then cat $c/cpu.stat; else echo "usage_nsec $(cat $c/cpuacct/cpuacct.usage 2>/dev/null || cat $c/cpu,cpuacct/cpuacct.usage 2>/dev/null)"; fi; }
        echo "@@time0"; date +%s%N; echo "@@cpu0"; cpu
        sleep 1
        echo "@@time1"; date +%s%N; echo "@@cpu1"; cpu
        if [ $v = 2 ]; then
          echo "@@memory"; cat $c/memory.current; echo "@@memorystat"; cat $c/memory.stat; echo "@@memorylimit"; cat $c/memory.max
          echo "@@cpulimit"; cat $c/cpu.max; echo "@@io"; cat $c/io.stat
        else
          m=$c/memory; [ -d $m ] || m=$c
          echo "@@memory"; cat $m/memory.usage_in_bytes; echo "@@memorystat"; cat $m/memory.stat; echo "@@memorylimit"; cat $m/memory.limit_in_bytes
          q=$c/cpu; [ -d $q ] || q=$c/cpu,cpuacct
          echo "@@cpulimit"; echo "$(cat $q/cpu.cfs_quota_us) $(cat $q/cpu.cfs_period_us)"
          echo "@@io"; cat $c/blkio/blkio.throttle.io_service_bytes 2>/dev/null || cat $c/blkio/blkio.io_service_bytes 2>/dev/null
        fi
        echo "@@net"; cat /proc/net/dev
        """;

    /// <summary>The figures in <paramref name="output"/>; null when the pod has no cgroup figures to read (no cgroup file was readable).</summary>
    public static ContainerStats? Parse(string output)
    {
        var sections = Split(output);
        if (!sections.TryGetValue("version", out var version) || !sections.ContainsKey("cpu0") || !sections.ContainsKey("memory")) return null;
        var v2 = version.Trim() == "2";
        var memory = Number(sections.GetValueOrDefault("memory"));
        if (memory is null && CpuNanos(sections.GetValueOrDefault("cpu0"), v2) is null) return null;
        var stat = Pairs(sections.GetValueOrDefault("memorystat"));
        // The page cache is not the container's own use: v2 names it inactive_file, v1 total_inactive_file.
        var cache = stat.GetValueOrDefault("inactive_file", stat.GetValueOrDefault("total_inactive_file", 0));
        var disk = v2 ? DiskV2(sections.GetValueOrDefault("io")) : DiskV1(sections.GetValueOrDefault("io"));
        var (rx, tx) = Network(sections.GetValueOrDefault("net"));
        var cpuLimit = CpuLimit(sections.GetValueOrDefault("cpulimit"));
        return new ContainerStats(
            Running: true,
            CpuCores: Cores(sections, v2),
            CpuLimitCores: cpuLimit,
            MemoryBytes: memory is { } used ? (cache > 0 && cache <= used ? used - cache : used) : null,
            MemoryLimitBytes: MemoryLimit(sections.GetValueOrDefault("memorylimit")),
            NetworkRxBytes: rx,
            NetworkTxBytes: tx,
            DiskReadBytes: disk.Read,
            DiskWriteBytes: disk.Write);
    }

    private static Dictionary<string, string> Split(string output)
    {
        var sections = new Dictionary<string, string>();
        string? name = null;
        var body = new System.Text.StringBuilder();
        foreach (var line in output.Split('\n'))
        {
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                if (name is not null) sections[name] = body.ToString();
                name = line[2..].Trim();
                body.Clear();
            }
            else if (name is not null) body.Append(line).Append('\n');
        }
        if (name is not null) sections[name] = body.ToString();
        return sections;
    }

    private static long? Number(string? text) => long.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static Dictionary<string, long> Pairs(string? text)
    {
        var pairs = new Dictionary<string, long>();
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && Number(parts[1]) is { } n) pairs[parts[0]] = n;
        }
        return pairs;
    }

    private static long? CpuNanos(string? text, bool v2)
    {
        var pairs = Pairs(text);
        if (v2) return pairs.TryGetValue("usage_usec", out var micro) ? micro * 1000 : null;
        return pairs.TryGetValue("usage_nsec", out var nano) ? nano : null;
    }

    private static double? Cores(Dictionary<string, string> sections, bool v2)
    {
        if (CpuNanos(sections.GetValueOrDefault("cpu0"), v2) is not { } before || CpuNanos(sections.GetValueOrDefault("cpu1"), v2) is not { } after) return null;
        if (Number(sections.GetValueOrDefault("time0")) is not { } start || Number(sections.GetValueOrDefault("time1")) is not { } end || end <= start || after < before) return null;
        return (double)(after - before) / (end - start);
    }

    private static double? CpuLimit(string? text)
    {
        var parts = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // v2 prints "max 100000" or "200000 100000"; v1 "-1 100000" or "200000 100000".
        if (parts.Length < 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota) || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period))
            return null;
        return quota > 0 && period > 0 ? (double)quota / period : null;
    }

    // "max" (v2) or a number near 2^63 (v1) is no limit.
    private static long? MemoryLimit(string? text)
        => Number(text) is > 0 and < (1L << 60) and var limit ? limit : null;

    private static (long? Read, long? Write) DiskV2(string? text)
    {
        long read = 0, write = 0;
        var any = false;
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            foreach (var field in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (field.StartsWith("rbytes=", StringComparison.Ordinal) && Number(field[7..]) is { } r) { read += r; any = true; }
                else if (field.StartsWith("wbytes=", StringComparison.Ordinal) && Number(field[7..]) is { } w) { write += w; any = true; }
            }
        return any ? (read, write) : (null, null);
    }

    private static (long? Read, long? Write) DiskV1(string? text)
    {
        long read = 0, write = 0;
        var any = false;
        foreach (var line in (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || Number(parts[2]) is not { } value) continue;
            if (parts[1] == "Read") { read += value; any = true; }
            else if (parts[1] == "Write") { write += value; any = true; }
        }
        return any ? (read, write) : (null, null);
    }

    // Every interface but the loopback, as the pod's traffic.
    private static (long? Rx, long? Tx) Network(string? text)
    {
        long rx = 0, tx = 0;
        var any = false;
        foreach (var line in (text ?? "").Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 0 || line[..colon].Trim() == "lo") continue;
            var fields = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 9 && Number(fields[0]) is { } received && Number(fields[8]) is { } sent) { rx += received; tx += sent; any = true; }
        }
        return any ? (rx, tx) : (null, null);
    }
}
