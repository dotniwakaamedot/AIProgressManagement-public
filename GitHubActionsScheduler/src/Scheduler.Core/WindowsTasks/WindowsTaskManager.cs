using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Xml;
using Scheduler.Core.Contracts;
using static Scheduler.Core.Contracts.WindowsTaskStatus;

[assembly: InternalsVisibleTo("Scheduler.Core.Tests")]

namespace Scheduler.Core.WindowsTasks;

public sealed class WindowsTaskManager : IWindowsTaskManager
{
    public const string TaskName = "GitHubActionsScheduler.Dispatcher";
    public WindowsTaskDefinition Definition { get; }

    private readonly string userSid;
    private readonly Func<ITaskFolder> openFolder;

    [SupportedOSPlatform("windows")]
    public WindowsTaskManager(string executablePath, string workingDirectory)
        : this(TaskName, executablePath, workingDirectory)
    {
    }

    [SupportedOSPlatform("windows")]
    internal WindowsTaskManager(string name, string executablePath, string workingDirectory)
    {
        using var user = WindowsIdentity.GetCurrent();
        Definition = Expected(name, executablePath, workingDirectory, user.Name);
        userSid = user.User!.Value;
        openFolder = () => new ComTaskFolder();
    }

    internal WindowsTaskManager(WindowsTaskDefinition definition, string sid, Func<ITaskFolder> openFolder)
    {
        Definition = definition;
        userSid = sid;
        this.openFolder = openFolder;
    }

    internal static WindowsTaskDefinition Expected(string name, string executablePath, string workingDirectory, string user) =>
        new(name, executablePath, workingDirectory, user, TimeSpan.FromMinutes(1),
            StartWhenAvailable: true, IgnoreNewInstances: true, RunWithHighestPrivileges: false);

    public Task<WindowsTaskReport> RegisterAsync(WindowsTaskDefinition definition, CancellationToken cancellationToken) =>
        RunAsync(definition.Name, folder =>
        {
            if (!ValidPaths(definition)) return new(InvalidPath);
            if (definition != Definition) return new(Conflict);

            // 同一内容での再登録は無操作。無効化済みなら無効のままにする。
            var current = Inspect(folder);
            if (current.Status != Missing) return current;

            folder.Create(Definition.Name, TaskXml.Build(Definition, userSid, DateTimeOffset.UtcNow), userSid);
            return Inspect(folder);
        }, cancellationToken);

    public Task<WindowsTaskReport> QueryAsync(string name, CancellationToken cancellationToken) =>
        RunAsync(name, Inspect, cancellationToken);

    public Task<WindowsTaskReport> SetEnabledAsync(string name, bool enabled, CancellationToken cancellationToken) =>
        RunAsync(name, folder =>
        {
            var current = Inspect(folder);
            if (current.Status != Succeeded && !(current.Status == InvalidPath && !enabled))
                return current;

            folder.SetEnabled(name, enabled);
            var result = Inspect(folder);
            return result.Status == Succeeded && result.Enabled != enabled
                ? result with { Status = Failed } : result;
        }, cancellationToken);

    public Task<WindowsTaskReport> UnregisterAsync(string name, CancellationToken cancellationToken) =>
        RunAsync(name, folder =>
        {
            var current = Inspect(folder);
            // 移動・削除済みの実行ファイルを参照する自分のタスクも解除可能。
            if (current.Status is not (Succeeded or InvalidPath)) return current;

            folder.Delete(name);
            var result = Inspect(folder);
            return result.Status == Missing ? new(Succeeded) : result with { Status = Conflict };
        }, cancellationToken);

    private WindowsTaskReport Inspect(ITaskFolder folder)
    {
        var item = folder.Read(Definition.Name);
        if (item is null) return new(Missing);
        if (item.RunLevel != 0) return new(Conflict);
        var user = TaskXml.RegisteredUser(item.Xml, Definition);
        if (string.IsNullOrWhiteSpace(user)) return new(Conflict);
        if (user != userSid && !user.Equals(Definition.User, StringComparison.OrdinalIgnoreCase))
            return new(Conflict, Definition with { User = user }, item.Enabled);
        return new(ValidPaths(Definition) ? Succeeded : InvalidPath, Definition, item.Enabled,
            item.LastResult, item.LastRunAtUtc, item.NextRunAtUtc);
    }

    private static bool ValidPaths(WindowsTaskDefinition definition) =>
        Path.IsPathFullyQualified(definition.ExecutablePath) &&
        Path.IsPathFullyQualified(definition.WorkingDirectory) &&
        Path.GetExtension(definition.ExecutablePath).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
        !definition.ExecutablePath.Contains('%') && !definition.WorkingDirectory.Contains('%') &&
        File.Exists(definition.ExecutablePath) && Directory.Exists(definition.WorkingDirectory);

    // COM オブジェクトは各操作のワーカースレッド内だけで使用する。
    private Task<WindowsTaskReport> RunAsync(string name, Func<ITaskFolder, WindowsTaskReport> action,
        CancellationToken cancellationToken) => Task.Run(() =>
    {
        if (name != Definition.Name) return new WindowsTaskReport(Conflict);
        try
        {
            using var folder = openFolder();
            cancellationToken.ThrowIfCancellationRequested();
            return action(folder);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException or XmlException)
        {
            return new WindowsTaskReport((uint)ex.HResult switch
            {
                0x80070005 or 0x80070522 or 0x80070569 => AccessDenied,
                0x80070002 => Missing,
                0x80070050 or 0x800700B7 => Conflict,
                _ => Failed
            });
        }
    }, cancellationToken);
}
