using System.Diagnostics;
using Grepdesk.Core;
using Grepdesk.Core.Developer;

namespace Grepdesk.MacOS;

public sealed class MacDevSystemInspector : IDevSystemInspector
{
    public bool SupportsFileLocks => false;
    public bool SupportsListeningPorts => false;

    public IReadOnlyList<FileLockProcess> FindLockingProcesses(string path, CancellationToken ct = default) => [];

    public IReadOnlyList<ListeningPortInfo> GetListeningPorts(CancellationToken ct = default) => [];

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
}
