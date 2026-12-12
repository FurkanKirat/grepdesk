namespace Grepdesk.Core.Developer;

public sealed record FileLockProcess(
    int Pid,
    string ProcessName,
    string? AppDescription,
    string? ExecutablePath,
    string? LockedPath);

public sealed record ListeningPortInfo(
    string Protocol,
    string LocalAddress,
    int Port,
    int Pid,
    string ProcessName,
    string? ExecutablePath);

public interface IDevSystemInspector
{
    bool SupportsFileLocks { get; }
    bool SupportsListeningPorts { get; }

    IReadOnlyList<FileLockProcess> FindLockingProcesses(string path, CancellationToken ct = default);
    IReadOnlyList<ListeningPortInfo> GetListeningPorts(CancellationToken ct = default);
    ShellActionResult KillProcess(int pid);
}
