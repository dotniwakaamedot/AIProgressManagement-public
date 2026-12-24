using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Scheduler.Core.Capacity;
using Scheduler.Core.Contracts;
using Scheduler.Core.Dispatching;
using Scheduler.Core.GitHub;
using Scheduler.Core.History;
using Scheduler.Core.Scheduling;
using Scheduler.Core.Storage;
using Scheduler.Core.WindowsTasks;

// 定期タスクは引数なし。手動 CLI のみ、最初の Console アクセス前に
// 呼び出し元の端末を利用する。端末がない場合も新規作成はしない。
if (args.Length > 0 && OperatingSystem.IsWindows())
    NativeConsole.AttachConsole(NativeConsole.ParentProcess);

var clock = TimeProvider.System;
Console.WriteLine($"Dispatcher 開始 {clock.GetUtcNow():O}");
int code;
try
{
    code = await RunAsync(args, clock, CancellationToken.None);
}
catch (StoreConflictException)
{
    code = Report(OperationStatus.Conflict);
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
{
    code = Report(OperationStatus.StorageError);
}
catch (Exception)
{
    // 外部 CLI や入力値を含み得る例外は出力しない。
    Console.Error.WriteLine("予期しないエラーで処理を中断しました。状態と履歴を確認してください。");
    code = 1;
}
Console.WriteLine($"Dispatcher 終了 {clock.GetUtcNow():O} ExitCode={code}");
return code;

static async Task<int> RunAsync(string[] arguments, TimeProvider clock, CancellationToken ct)
{
    if (arguments is ["--help"])
    {
        Console.WriteLine("""
            Scheduler.Dispatcher.exe [--data-dir 絶対パス] [--dry-run]
                                     [--data-dir 絶対パス] --manual タスクID [--request-id GUID] [--dry-run]
                                     [--data-dir 絶対パス] --diagnose タスクID
                                     [--data-dir 絶対パス] --init
                                     --register | --status | --enable | --disable | --unregister
            引数なしは定期判定。--dry-run と --diagnose は送信しません。
            GitHub 接続には GAS_GH_PATH と GAS_GITHUB_HOST が必要です。
            """);
        return 0;
    }

    if (arguments is ["--register" or "--status" or "--enable" or "--disable" or "--unregister"])
        return await ManageTaskAsync(arguments[0], ct);

    string? directory = null;
    if (arguments is ["--data-dir", var path, .. var remaining])
    {
        if (!Path.IsPathFullyQualified(path))
            return Report(OperationStatus.InvalidRequest);
        directory = path;
        arguments = remaining;
    }

    FileSchedulerStore store;
    try
    {
        store = directory is null ? new FileSchedulerStore() : new FileSchedulerStore(directory);
    }
    catch (ArgumentException)
    {
        return Report(OperationStatus.InvalidRequest);
    }

    if (arguments is ["--init"])
    {
        await using var session = await store.TryAcquireAsync(ct);
        if (session is null)
            return Report(OperationStatus.Busy);
        await session.InitializeAsync(ct);
        return Report(OperationStatus.Completed);
    }

    if (arguments is ["--diagnose", var id] && ValidId(id))
        return TryGetClient(clock) is { } client
            ? await DiagnoseAsync(store, client, id, clock, ct) : 7;

    var dryRun = arguments is [.., "--dry-run"];
    if (dryRun)
        arguments = arguments[..^1];
    DispatchRequest? request = arguments switch
    {
        [] => new ScheduledRequest(dryRun),
        ["--manual", var task] when ValidId(task) => new ManualRequest(task, Guid.NewGuid(), dryRun),
        ["--manual", var task, "--request-id", var value]
            when ValidId(task) && Guid.TryParse(value, out var guid) && guid != Guid.Empty
                => new ManualRequest(task, guid, dryRun),
        _ => null
    };
    if (request is null)
        return Report(OperationStatus.InvalidRequest);
    if (TryGetClient(clock) is not { } github)
        return 7;

    var history = new JsonLinesHistoryStore(Path.Combine(store.DataDirectory, "history"));
    var dispatcher = new Dispatcher(store, github, history, new ScheduleCalculator(), new CapacityEvaluator(), clock);
    if (request is ManualRequest manual)
        Console.WriteLine($"RequestId={manual.RequestId}");
    var report = await dispatcher.ExecuteAsync(request, ct);
    Console.WriteLine($"DryRun={report.DryRun} Decisions={report.Decisions.Count}");
    foreach (var decision in report.Decisions)
    {
        Console.WriteLine($"DecisionId={decision.DecisionId} TaskId={Label(decision.TaskId)} " +
            $"{decision.Trigger} {decision.Result} {decision.Reason} " +
            $"ScheduledAtUtc={decision.ScheduledAtUtc:O} RunId={decision.RunId}");
    }

    var code = Report(report.Status);
    if (code == 0 && report.Decisions.Any(d => d.Result is DecisionResult.ApiError or DecisionResult.AuthError
            or DecisionResult.DispatchError or DecisionResult.DispatchUnknown))
        return 5;
    return code;
}

static bool ValidId(string value) =>
    !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal);

// GitHub 応答や設定に由来する識別子は短い単一行だけを表示する。
static string Label(string? value) =>
    value is { Length: > 0 and <= 255 } &&
    value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/') &&
    !Regex.IsMatch(value, @"github_pat_|gh[pousr]_|bearer|token|password|secret|authorization|stdout|stderr",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
        ? value : "（非表示）";

static int Report(OperationStatus status)
{
    Console.WriteLine($"Status={status}");
    return status switch
    {
        OperationStatus.Completed => 0,
        OperationStatus.InvalidRequest => 2,
        OperationStatus.Busy or OperationStatus.Conflict => 3,
        OperationStatus.StorageError or OperationStatus.HistoryError => 4,
        _ => 1
    };
}

static GitHubCliClient? TryGetClient(TimeProvider clock)
{
    // 実行ファイルと許可ホストをスケジュールの内容や作業ディレクトリから取得しない。
    var path = Environment.GetEnvironmentVariable("GAS_GH_PATH");
    var host = Environment.GetEnvironmentVariable("GAS_GITHUB_HOST");
    if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path) &&
        !string.IsNullOrWhiteSpace(host) && !host.EndsWith('.'))
    {
        try
        {
            return new GitHubCliClient(path, host, clock);
        }
        catch (ArgumentException) { /* 許可ホストの形式はクライアントが検証する。 */ }
    }
    Console.Error.WriteLine("GAS_GH_PATH に gh.exe の絶対パス、GAS_GITHUB_HOST に承認済みホストを設定してください。");
    return null;
}

static async Task<int> DiagnoseAsync(ISchedulerStore store, IGitHubClient github, string id,
    TimeProvider clock, CancellationToken ct)
{
    await using var session = await store.TryAcquireAsync(ct);
    if (session is null)
        return Report(OperationStatus.Busy);
    var snapshot = await session.LoadAsync(ct);
    var task = snapshot.Schedules.Schedules.SingleOrDefault(t => t.Id == id);
    if (task is null)
        return Report(OperationStatus.InvalidRequest);

    var state = snapshot.State;
    var host = task.Target.Repository.Host;
    bool SameHost(RateLimit item) => item.Host.Equals(host, StringComparison.OrdinalIgnoreCase);
    if (state.RateLimits.Any(item => SameHost(item) && item.RetryAfterUtc > clock.GetUtcNow()))
    {
        Console.WriteLine($"Status={ReadStatus.RateLimited}");
        return 5;
    }

    var result = await github.DiagnoseAsync(task, ct);
    Console.WriteLine($"Status={result.Status}");
    if (result.RetryAfterUtc is { } retry)
    {
        // GET でも制限は実際に発生する。予定や予約は変更しない。
        var others = state.RateLimits.Where(item => !SameHost(item));
        var updated = state with { RateLimits = [.. others, new RateLimit(host, retry.ToUniversalTime())] };
        await session.SaveStateAsync(updated, state.Revision, ct);
    }
    if (result.Status != ReadStatus.Complete || result.Data is not { } checks)
        return 5;

    Console.WriteLine($"Host={Label(checks.Host)} User={Label(checks.User)} DefaultBranch={Label(checks.DefaultBranch)}");
    Console.WriteLine($"WorkflowEnabled={checks.WorkflowEnabled} RefExists={checks.RefExists} " +
        $"InputsValid={checks.InputsValid} DispatchPermission={checks.DispatchPermission}");
    return checks is { WorkflowEnabled: CheckStatus.Passed, RefExists: CheckStatus.Passed,
        InputsValid: CheckStatus.Passed } ? 0 : 5;
}

static async Task<int> ManageTaskAsync(string command, CancellationToken ct)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("タスク管理には Windows が必要です。");
        return 6;
    }

    var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    var executable = Path.Combine(directory, "Scheduler.Dispatcher.exe");
    if (command is "--register" or "--enable")
    {
        if (TryGetClient(TimeProvider.System) is null)
            return 7;
        if (!executable.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("登録・有効化には Scheduler.Dispatcher.exe を直接起動してください。");
            return 6;
        }
    }
    var manager = new WindowsTaskManager(executable, directory);
    var name = manager.Definition.Name;
    var report = command switch
    {
        "--register" => await manager.RegisterAsync(manager.Definition, ct),
        "--unregister" => await manager.UnregisterAsync(name, ct),
        "--enable" or "--disable" => await manager.SetEnabledAsync(name, command == "--enable", ct),
        _ => await manager.QueryAsync(name, ct)
    };
    Console.WriteLine($"WindowsTask={report.Status} Enabled={report.Enabled} LastResult={report.LastResult} " +
        $"LastRunAtUtc={report.LastRunAtUtc:O} NextRunAtUtc={report.NextRunAtUtc:O}");
    return report.Status switch
    {
        WindowsTaskStatus.Succeeded => 0,
        WindowsTaskStatus.Conflict => 3,
        _ => 6
    };
}

internal static class NativeConsole
{
    internal const uint ParentProcess = 0xffffffff;

    [DllImport("kernel32.dll")]
    internal static extern bool AttachConsole(uint processId);
}
