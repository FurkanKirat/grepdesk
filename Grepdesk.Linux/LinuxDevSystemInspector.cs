using System.Diagnostics;
using System.Globalization;
using System.Net;
using Grepdesk.Core;
using Grepdesk.Core.Developer;

namespace Grepdesk.Linux;

public sealed class LinuxDevSystemInspector : IDevSystemInspector
{
    public bool SupportsFileLocks => false;
    public bool SupportsListeningPorts => true;

    public IReadOnlyList<FileLockProcess> FindLockingProcesses(string path, CancellationToken ct = default) => [];

    public IReadOnlyList<ListeningPortInfo> GetListeningPorts(CancellationToken ct = default)
    {
        var results = new List<ListeningPortInfo>();
        ReadProcFile("/proc/net/tcp", "TCP", ipv6: false, results);
        ReadProcFile("/proc/net/tcp6", "TCP", ipv6: true, results);
        ReadProcFile("/proc/net/udp", "UDP", ipv6: false, results);
        ReadProcFile("/proc/net/udp6", "UDP", ipv6: true, results);
        return results.OrderBy(p => p.Port).ThenBy(p => p.Protocol, StringComparer.Ordinal).ToList();
    }

    public ShellActionResult KillProcess(int pid)
    {
        if (pid <= 1 || pid == Environment.ProcessId)
            return ShellActionResult.Failure(ShellActionStatus.OperationFailed);

        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: false);
            return ShellActionResult.Success(null);
        }
        catch (Exception ex)
        {
            return ShellActionResult.Failure(ShellActionStatus.OperationFailed, ex);
        }
    }

    public static IReadOnlyList<ListeningPortInfo> ParseProcNetTable(string content, string protocol, bool ipv6)
    {
        var entries = new List<ListeningPortInfo>();
        if (string.IsNullOrWhiteSpace(content)) return entries;

        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < lines.Length; i++)
        {
            var cols = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cols.Length < 4) continue;

            // For TCP, state "0A" (10) is TCP_LISTEN
            if (protocol == "TCP" && !string.Equals(cols[3], "0A", StringComparison.OrdinalIgnoreCase))
                continue;

            var local = cols[1];
            var colon = local.IndexOf(':');
            if (colon <= 0 || colon + 1 >= local.Length) continue;

            if (!int.TryParse(local[(colon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port) || port <= 0)
                continue;

            var addrHex = local[..colon];
            var addr = ParseHexAddress(addrHex, ipv6);
            entries.Add(new ListeningPortInfo(protocol, addr, port, 0, protocol, null));
        }

        return entries;
    }

    private static string ParseHexAddress(string hex, bool ipv6)
    {
        if (!ipv6 && hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v4))
            return new IPAddress(v4).ToString();

        if (ipv6 && hex.Length == 32)
        {
            var bytes = new byte[16];
            for (var g = 0; g < 4; g++)
            {
                if (!uint.TryParse(hex.AsSpan(g * 8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var word))
                    return hex;
                var wBytes = BitConverter.GetBytes(word);
                Buffer.BlockCopy(wBytes, 0, bytes, g * 4, 4);
            }
            return new IPAddress(bytes).ToString();
        }

        return hex;
    }

    private static void ReadProcFile(string path, string protocol, bool ipv6, List<ListeningPortInfo> results)
    {
        try
        {
            if (File.Exists(path))
                results.AddRange(ParseProcNetTable(File.ReadAllText(path), protocol, ipv6));
        }
        catch { /* procfs unreadable */ }
    }
}
