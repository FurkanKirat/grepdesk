using Grepdesk.Core;
using Grepdesk.Core.Developer;
using Grepdesk.Linux;
using Grepdesk.Windows;

namespace Grepdesk.Tests;

public class DevSystemInspectorTests
{
    [Fact]
    public void Linux_proc_net_tcp_parser_extracts_listening_ports_only()
    {
        const string sample = """
              sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
               0: 0100007F:0BB8 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 12345 1 00000000 100 0 0 10 0
               1: 00000000:1388 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 12346 1 00000000 100 0 0 10 0
               2: 0100007F:9999 0100007F:0BB8 01 00000000:00000000 00:00000000 00000000  1000        0 12347 1 00000000 100 0 0 10 0
            """;

        var ports = LinuxDevSystemInspector.ParseProcNetTable(sample, "TCP", ipv6: false);
        Assert.Equal(2, ports.Count);
        Assert.Equal(3000, ports[0].Port);
        Assert.Equal("127.0.0.1", ports[0].LocalAddress);
        Assert.Equal(5000, ports[1].Port);
        Assert.Equal("0.0.0.0", ports[1].LocalAddress);
    }

    [Fact]
    public void Linux_proc_net_tcp6_parser_handles_ipv6_loopback()
    {
        const string sample = """
              sl  local_address                         remote_address                        st
               0: 00000000000000000000000001000000:1F90 00000000000000000000000000000000:0000 0A
            """;

        var ports = LinuxDevSystemInspector.ParseProcNetTable(sample, "TCP", ipv6: true);
        Assert.Single(ports);
        Assert.Equal(8080, ports[0].Port);
        Assert.Equal("::1", ports[0].LocalAddress);
    }

    [Fact]
    public void Windows_kill_process_refuses_system_and_self_pids()
    {
        if (!OperatingSystem.IsWindows()) return;

        var inspector = new WindowsDevSystemInspector();
        Assert.False(inspector.KillProcess(0).IsSuccess);
        Assert.False(inspector.KillProcess(4).IsSuccess);
        Assert.False(inspector.KillProcess(Environment.ProcessId).IsSuccess);
    }

    [Fact]
    public void Windows_get_listening_ports_returns_valid_entries()
    {
        if (!OperatingSystem.IsWindows()) return;

        var inspector = new WindowsDevSystemInspector();
        var ports = inspector.GetListeningPorts();
        Assert.NotNull(ports);
        Assert.All(ports, p =>
        {
            Assert.InRange(p.Port, 1, 65535);
            Assert.True(p.Protocol is "TCP" or "UDP");
        });
    }

    [Fact]
    public void Windows_find_locking_processes_handles_locked_file_without_throwing()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var tmp = new TempDir();
        var path = tmp.Combine("locked.txt");
        using var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        fs.WriteByte(42);
        fs.Flush();

        var inspector = new WindowsDevSystemInspector();
        var procs = inspector.FindLockingProcesses(path);
        Assert.NotNull(procs);
        // Restart Manager typically reports the current test process, though some sandboxes restrict RM.
        if (procs.Count > 0)
            Assert.All(procs, p => Assert.True(p.Pid > 0));
    }
}
