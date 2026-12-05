using ILD.Core.Services.RunHosts.Kubernetes;

namespace ILD.Tests;

public sealed class PodStatsParserTests
{
    private const string Net = """
        @@net
        Inter-|   Receive                                                |  Transmit
         face |bytes    packets errs drop fifo frame compressed multicast|bytes    packets errs drop fifo colls carrier compressed
            lo:  900000    1000    0    0    0     0          0         0   900000    1000    0    0    0     0       0          0
          eth0:    2048      20    0    0    0     0          0         0      512       9    0    0    0     0       0          0
        """;

    // What the script prints on a cgroup v2 node: cpu.stat in microseconds, a memory limit, a CPU quota, per-device io.stat.
    private const string V2 = """
        @@version
        2
        @@time0
        1000000000000
        @@cpu0
        usage_usec 5000000
        user_usec 3000000
        system_usec 2000000
        @@time1
        1001000000000
        @@cpu1
        usage_usec 5500000
        user_usec 3300000
        system_usec 2200000
        @@memory
        104857600
        @@memorystat
        anon 50000000
        file 60000000
        inactive_file 10485760
        active_file 40000000
        @@memorylimit
        1073741824
        @@cpulimit
        200000 100000
        @@io
        259:0 rbytes=1048576 wbytes=2097152 rios=10 wios=20 dbytes=0 dios=0
        259:1 rbytes=1024 wbytes=0 rios=1 wios=0 dbytes=0 dios=0
        """ + "\n" + Net;

    private const string V1 = """
        @@version
        1
        @@time0
        1000000000000
        @@cpu0
        usage_nsec 8000000000
        @@time1
        1002000000000
        @@cpu1
        usage_nsec 9000000000
        @@memory
        209715200
        @@memorystat
        cache 30000000
        total_inactive_file 9715200
        rss 100000000
        @@memorylimit
        9223372036854771712
        @@cpulimit
        -1 100000
        @@io
        8:0 Read 4096
        8:0 Write 8192
        8:0 Sync 12288
        8:0 Async 0
        8:0 Total 12288
        """ + "\n" + Net;

    [Fact]
    public void Reads_a_cgroup_v2_pod_against_its_limits()
    {
        var stats = PodStatsParser.Parse(V2)!;

        Assert.True(stats.Running);
        Assert.Equal(0.5, stats.CpuCores!.Value, 6); // 0.5 s of CPU in 1 s
        Assert.Equal(2.0, stats.CpuLimitCores);
        Assert.Equal(94_371_840, stats.MemoryBytes); // usage less the inactive file cache
        Assert.Equal(1_073_741_824, stats.MemoryLimitBytes);
        Assert.Equal(2048, stats.NetworkRxBytes); // the loopback is not the pod's traffic
        Assert.Equal(512, stats.NetworkTxBytes);
        Assert.Equal(1_049_600, stats.DiskReadBytes);
        Assert.Equal(2_097_152, stats.DiskWriteBytes);
    }

    [Fact]
    public void Reads_a_cgroup_v1_pod_with_no_limits()
    {
        var stats = PodStatsParser.Parse(V1)!;

        Assert.Equal(0.5, stats.CpuCores!.Value, 6);
        Assert.Null(stats.CpuLimitCores);
        Assert.Equal(200_000_000, stats.MemoryBytes);
        Assert.Null(stats.MemoryLimitBytes); // the v1 "no limit" is a number near 2^63
        Assert.Equal(4096, stats.DiskReadBytes);
        Assert.Equal(8192, stats.DiskWriteBytes);
    }

    [Fact]
    public void A_v2_pod_with_no_limits_reports_none()
    {
        var stats = PodStatsParser.Parse(V2.Replace("1073741824", "max").Replace("200000 100000", "max 100000"))!;

        Assert.Null(stats.MemoryLimitBytes);
        Assert.Null(stats.CpuLimitCores);
    }

    [Fact]
    public void Leaves_out_what_the_pod_does_not_expose()
    {
        var stats = PodStatsParser.Parse(V2.Replace("rbytes=", "r=").Replace("wbytes=", "w="))!;

        Assert.Null(stats.DiskReadBytes);
        Assert.NotNull(stats.MemoryBytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cat: /sys/fs/cgroup/cpu.stat: No such file or directory")]
    public void A_pod_without_readable_cgroup_files_gives_no_figures(string output)
        => Assert.Null(PodStatsParser.Parse(output));
}
