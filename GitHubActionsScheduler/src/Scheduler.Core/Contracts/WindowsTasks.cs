namespace Scheduler.Core.Contracts;

public sealed record WindowsTaskDefinition(
    string Name, string ExecutablePath, string WorkingDirectory, string User,
    TimeSpan Interval, bool StartWhenAvailable, bool IgnoreNewInstances, bool RunWithHighestPrivileges);

public enum WindowsTaskStatus { Succeeded, Missing, Conflict, AccessDenied, InvalidPath, Failed }

public sealed record WindowsTaskReport(
    WindowsTaskStatus Status, WindowsTaskDefinition? Definition = null, bool? Enabled = null,
    int? LastResult = null, DateTimeOffset? LastRunAtUtc = null, DateTimeOffset? NextRunAtUtc = null);

public interface IWindowsTaskManager
{
    Task<WindowsTaskReport> RegisterAsync(WindowsTaskDefinition definition, CancellationToken cancellationToken);
    Task<WindowsTaskReport> UnregisterAsync(string name, CancellationToken cancellationToken);
    Task<WindowsTaskReport> SetEnabledAsync(string name, bool enabled, CancellationToken cancellationToken);
    Task<WindowsTaskReport> QueryAsync(string name, CancellationToken cancellationToken);
}
