using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Grepdesk.Core;
using Grepdesk.Core.Developer;

namespace Grepdesk.Windows;

[SupportedOSPlatform("windows")]
public sealed class WindowsDevSystemInspector : IDevSystemInspector
{
    private const int MaxDirectoryLockFiles = 500;
    private const int LockBatchSize = 64;

    public bool SupportsFileLocks => true;
    public bool SupportsListeningPorts => true;

    public IReadOnlyList<FileLockProcess> FindLockingProcesses(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return [];

        var targets = new List<string>();
        if (File.Exists(path))
        {
            targets.Add(Path.GetFullPath(path));
        }
        else if (Directory.Exists(path))
        {
            EnumerateFilesSafely(path, targets, MaxDirectoryLockFiles, ct);
        }
        else
        {
            return [];
        }

        if (targets.Count == 0)
            return [];

        var byPid = new Dictionary<int, FileLockProcess>();
        var pidCache = new Dictionary<int, (string Name, string? ExePath)>();

        for (var offset = 0; offset < targets.Count; offset += LockBatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(LockBatchSize, targets.Count - offset);
            var batch = targets.GetRange(offset, count).ToArray();
            QueryRestartManagerBatch(batch, byPid, pidCache, targets.Count == 1 ? batch[0] : path);
        }

        return byPid.Values.OrderBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Pid).ToList();
    }

    public IReadOnlyList<ListeningPortInfo> GetListeningPorts(CancellationToken ct = default)
    {
        var results = new List<ListeningPortInfo>();
        var seen = new HashSet<(string Protocol, string Address, int Port, int Pid)>();
        var pidCache = new Dictionary<int, (string Name, string? ExePath)>();

        ReadTcp4(results, seen, pidCache, ct);
        ReadTcp6(results, seen, pidCache, ct);
        ReadUdp4(results, seen, pidCache, ct);
        ReadUdp6(results, seen, pidCache, ct);

        results.Sort((a, b) =>
        {
            var cmp = a.Port.CompareTo(b.Port);
            if (cmp != 0) return cmp;
            cmp = string.Compare(a.Protocol, b.Protocol, StringComparison.Ordinal);
            return cmp != 0 ? cmp : a.Pid.CompareTo(b.Pid);
        });

        return results;
    }

    public ShellActionResult KillProcess(int pid)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
            return ShellActionResult.Failure(ShellActionStatus.OperationFailed);

        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: false);
            return ShellActionResult.Success(null);
        }
        catch (ArgumentException ex)
        {
            return ShellActionResult.Failure(ShellActionStatus.PathNotFound, ex);
        }
        catch (Exception ex)
        {
            return ShellActionResult.Failure(ShellActionStatus.OperationFailed, ex);
        }
    }

    private static void EnumerateFilesSafely(string root, List<string> targets, int limit, CancellationToken ct)
    {
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(root));

        while (stack.Count > 0 && targets.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            try
            {
                foreach (var file in dir.EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    targets.Add(file.FullName);
                    if (targets.Count >= limit) return;
                }
            }
            catch { /* inaccessible */ }

            try
            {
                foreach (var sub in dir.EnumerateDirectories())
                {
                    if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint) && sub.LinkTarget is not null)
                        continue;
                    stack.Push(sub);
                }
            }
            catch { /* inaccessible */ }
        }
    }

    private static void QueryRestartManagerBatch(
        string[] resources,
        Dictionary<int, FileLockProcess> byPid,
        Dictionary<int, (string Name, string? ExePath)> pidCache,
        string lockedPath)
    {
        var key = Guid.NewGuid().ToString("N");
        if (RmStartSession(out var handle, 0, key) != 0)
            return;

        try
        {
            if (RmRegisterResources(handle, (uint)resources.Length, resources, 0, null, 0, null) != 0)
                return;

            uint needed = 0;
            uint count = 0;
            var res = RmGetList(handle, out needed, ref count, null, out _);
            if (res == ErrorMoreData && needed > 0)
            {
                var infos = new RmProcessInfo[needed];
                count = needed;
                res = RmGetList(handle, out needed, ref count, infos, out _);
                if (res != 0) return;

                for (var i = 0; i < count; i++)
                {
                    var pid = infos[i].Process.dwProcessId;
                    if (pid <= 0 || byPid.ContainsKey(pid)) continue;

                    var (procName, exePath) = GetProcessInfo(pid, pidCache);
                    var desc = string.IsNullOrWhiteSpace(infos[i].strAppName) ? null : infos[i].strAppName;
                    var displayName = !string.IsNullOrWhiteSpace(procName) ? procName : (desc ?? $"PID {pid}");
                    byPid[pid] = new FileLockProcess(pid, displayName, desc, exePath, lockedPath);
                }
            }
        }
        finally
        {
            RmEndSession(handle);
        }
    }

    private static (string Name, string? ExePath) GetProcessInfo(int pid, Dictionary<int, (string Name, string? ExePath)> cache)
    {
        if (cache.TryGetValue(pid, out var cached))
            return cached;

        var name = $"PID {pid}";
        string? exe = null;
        try
        {
            using var proc = Process.GetProcessById(pid);
            name = proc.ProcessName;
            try { exe = proc.MainModule?.FileName; }
            catch { /* protected / system / bitness mismatch */ }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }

        var info = (name, exe);
        cache[pid] = info;
        return info;
    }

    private static int NetworkPortToHost(uint rawPort) =>
        (int)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF));

    private static void ReadTcp4(
        List<ListeningPortInfo> results,
        HashSet<(string, string, int, int)> seen,
        Dictionary<int, (string Name, string? ExePath)> cache,
        CancellationToken ct)
    {
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, true, AfInet, TcpTableOwnerPidListener, 0);
        if (size <= 0) return;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, true, AfInet, TcpTableOwnerPidListener, 0) != 0)
                return;

            var count = Marshal.ReadInt32(buffer);
            var rowPtr = buffer + 4;
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();

            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                rowPtr += rowSize;

                var port = NetworkPortToHost(row.localPort);
                var addr = new IPAddress(row.localAddr).ToString();
                var pid = unchecked((int)row.owningPid);
                if (port <= 0 || !seen.Add(("TCP", addr, port, pid))) continue;

                var (name, exe) = GetProcessInfo(pid, cache);
                results.Add(new ListeningPortInfo("TCP", addr, port, pid, name, exe));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ReadTcp6(
        List<ListeningPortInfo> results,
        HashSet<(string, string, int, int)> seen,
        Dictionary<int, (string Name, string? ExePath)> cache,
        CancellationToken ct)
    {
        var size = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref size, true, AfInet6, TcpTableOwnerPidListener, 0);
        if (size <= 0) return;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, true, AfInet6, TcpTableOwnerPidListener, 0) != 0)
                return;

            var count = Marshal.ReadInt32(buffer);
            var rowPtr = buffer + 4;
            var rowSize = Marshal.SizeOf<MibTcp6RowOwnerPid>();

            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var row = Marshal.PtrToStructure<MibTcp6RowOwnerPid>(rowPtr);
                rowPtr += rowSize;

                var port = NetworkPortToHost(row.localPort);
                var addr = new IPAddress(row.localAddr).ToString();
                var pid = unchecked((int)row.owningPid);
                if (port <= 0 || !seen.Add(("TCP", addr, port, pid))) continue;

                var (name, exe) = GetProcessInfo(pid, cache);
                results.Add(new ListeningPortInfo("TCP", addr, port, pid, name, exe));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ReadUdp4(
        List<ListeningPortInfo> results,
        HashSet<(string, string, int, int)> seen,
        Dictionary<int, (string Name, string? ExePath)> cache,
        CancellationToken ct)
    {
        var size = 0;
        _ = GetExtendedUdpTable(IntPtr.Zero, ref size, true, AfInet, UdpTableOwnerPid, 0);
        if (size <= 0) return;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buffer, ref size, true, AfInet, UdpTableOwnerPid, 0) != 0)
                return;

            var count = Marshal.ReadInt32(buffer);
            var rowPtr = buffer + 4;
            var rowSize = Marshal.SizeOf<MibUdpRowOwnerPid>();

            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var row = Marshal.PtrToStructure<MibUdpRowOwnerPid>(rowPtr);
                rowPtr += rowSize;

                var port = NetworkPortToHost(row.localPort);
                var addr = new IPAddress(row.localAddr).ToString();
                var pid = unchecked((int)row.owningPid);
                if (port <= 0 || !seen.Add(("UDP", addr, port, pid))) continue;

                var (name, exe) = GetProcessInfo(pid, cache);
                results.Add(new ListeningPortInfo("UDP", addr, port, pid, name, exe));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static void ReadUdp6(
        List<ListeningPortInfo> results,
        HashSet<(string, string, int, int)> seen,
        Dictionary<int, (string Name, string? ExePath)> cache,
        CancellationToken ct)
    {
        var size = 0;
        _ = GetExtendedUdpTable(IntPtr.Zero, ref size, true, AfInet6, UdpTableOwnerPid, 0);
        if (size <= 0) return;

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buffer, ref size, true, AfInet6, UdpTableOwnerPid, 0) != 0)
                return;

            var count = Marshal.ReadInt32(buffer);
            var rowPtr = buffer + 4;
            var rowSize = Marshal.SizeOf<MibUdp6RowOwnerPid>();

            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var row = Marshal.PtrToStructure<MibUdp6RowOwnerPid>(rowPtr);
                rowPtr += rowSize;

                var port = NetworkPortToHost(row.localPort);
                var addr = new IPAddress(row.localAddr).ToString();
                var pid = unchecked((int)row.owningPid);
                if (port <= 0 || !seen.Add(("UDP", addr, port, pid))) continue;

                var (name, exe) = GetProcessInfo(pid, cache);
                results.Add(new ListeningPortInfo("UDP", addr, port, pid, name, exe));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ---- Restart Manager P/Invoke ----
    private const int ErrorMoreData = 234;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
        public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
        public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[] rgsFilenames,
        uint nApplications,
        RmUniqueProcess[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RmProcessInfo[]? rgAffectedApps,
        out uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    // ---- IP Helper P/Invoke ----
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int TcpTableOwnerPidListener = 3;
    private const int UdpTableOwnerPid = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] remoteAddr;
        public uint remoteScopeId;
        public uint remotePort;
        public uint state;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdpRowOwnerPid
    {
        public uint localAddr;
        public uint localPort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibUdp6RowOwnerPid
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        public uint owningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable, ref int dwOutBufLen, [MarshalAs(UnmanagedType.Bool)] bool sort,
        int ipVersion, int tblClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable, ref int dwOutBufLen, [MarshalAs(UnmanagedType.Bool)] bool sort,
        int ipVersion, int tblClass, uint reserved);
}
