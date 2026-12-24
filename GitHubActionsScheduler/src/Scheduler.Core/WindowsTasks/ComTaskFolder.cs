using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Scheduler.Core.WindowsTasks;

internal sealed record RegisteredTask(string Xml, int RunLevel, bool Enabled, int? LastResult, DateTimeOffset? LastRunAtUtc,
    DateTimeOffset? NextRunAtUtc);

internal interface ITaskFolder : IDisposable
{
    RegisteredTask? Read(string name);
    void Create(string name, string xml, string sid);
    void SetEnabled(string name, bool enabled);
    void Delete(string name);
}

[SupportedOSPlatform("windows")]
internal sealed class ComTaskFolder : ITaskFolder
{
    private const int TaskCreate = 2;
    private const int LogonInteractiveToken = 3;
    private const int TaskHasNotRun = 0x00041303;
    private readonly dynamic folder;

    public ComTaskFolder()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        try
        {
            service.Connect();
            folder = service.GetFolder(@"\");
        }
        finally
        {
            Marshal.ReleaseComObject(service);
        }
    }

    public RegisteredTask? Read(string name)
    {
        dynamic task;
        try
        {
            task = folder.GetTask(name);
        }
        catch (Exception ex) when ((uint)ex.HResult == 0x80070002)
        {
            return null;
        }

        try
        {
            int result = task.LastTaskResult;
            var last = result == TaskHasNotRun ? null : ToUtc((DateTime)task.LastRunTime);
            bool enabled = task.Enabled;
            int runLevel = ReadRunLevel(task);
            return new((string)task.Xml, runLevel, enabled, last is null ? null : result,
                last, enabled ? ToUtc((DateTime)task.NextRunTime) : null);
        }
        finally
        {
            Marshal.ReleaseComObject(task);
        }
    }

    // 登録後の XML は通常権限の RunLevel を省くことがあるため、COM でも実際の権限を確認する。
    private static int ReadRunLevel(dynamic task)
    {
        dynamic definition = task.Definition;
        try
        {
            dynamic principal = definition.Principal;
            try { return principal.RunLevel; }
            finally { Marshal.ReleaseComObject(principal); }
        }
        finally
        {
            Marshal.ReleaseComObject(definition);
        }
    }

    // タスク スケジューラはローカル日時を返す。未実行などの既定日を実績として扱わない。
    private static DateTimeOffset? ToUtc(DateTime local) =>
        local.Year <= 1900 ? null : new DateTimeOffset(local).ToUniversalTime();

    public void Create(string name, string xml, string sid)
    {
        // 事前照会後に別の登録が割り込んでも、既存タスクを更新しない。
        object task = folder.RegisterTask(name, xml, TaskCreate, sid, null, LogonInteractiveToken, null);
        Marshal.ReleaseComObject(task);
    }

    public void SetEnabled(string name, bool enabled)
    {
        dynamic task = folder.GetTask(name);
        try
        {
            task.Enabled = enabled;
        }
        finally
        {
            Marshal.ReleaseComObject(task);
        }
    }

    public void Delete(string name) => folder.DeleteTask(name, 0);
    public void Dispose() => Marshal.ReleaseComObject(folder);
}
