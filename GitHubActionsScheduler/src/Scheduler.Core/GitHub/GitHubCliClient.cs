using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Scheduler.Core.Contracts;

[assembly: InternalsVisibleTo("Scheduler.Core.Tests")]

namespace Scheduler.Core.GitHub;

/// <summary>承認したホストごとに作成する。設定ファイルから CLI のパスや許可ホストを決めない。</summary>
public sealed partial class GitHubCliClient : IGitHubClient, IRepositoryCatalog
{
    private readonly string _executable;
    private readonly string _host;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;
    private readonly ExecuteCommand _execute;

    internal delegate Task<(int ExitCode, string Output)> ExecuteCommand(
        ProcessStartInfo command, byte[]? input, CancellationToken cancellationToken);

    public GitHubCliClient(string executablePath, string approvedHost, TimeProvider? clock = null,
        TimeSpan? timeout = null)
        : this(executablePath, approvedHost, ExecuteAsync, clock, timeout) { }

    internal GitHubCliClient(string executablePath, string approvedHost, ExecuteCommand execute,
        TimeProvider? clock = null, TimeSpan? timeout = null)
    {
        if (!Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("An absolute gh path is required.", nameof(executablePath));
        if (Uri.CheckHostName(approvedHost) != UriHostNameType.Dns ||
            approvedHost.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')))
            throw new ArgumentException("A DNS hostname is required.", nameof(approvedHost));

        _executable = executablePath;
        _host = approvedHost.ToLowerInvariant();
        _clock = clock ?? TimeProvider.System;
        _execute = execute;
        _timeout = timeout ?? TimeSpan.FromSeconds(45);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    private static async Task<(int, string)> ExecuteAsync(ProcessStartInfo command, byte[]? input,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(command) ?? throw new IOException();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            // gh はエラー時に入力値や認証関連の情報を返し得る。ログや例外に渡さない。
            var drain = DrainErrorAsync(process.StandardError.BaseStream, cancellationToken);
            if (input != null)
                await process.StandardInput.BaseStream.WriteAsync(input, cancellationToken);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken);
            var networkFailure = await drain;
            var response = await output;
            if (input == null && process.ExitCode == 1 && response.Length == 0 && networkFailure)
                throw new ApiFailure(ReadStatus.ApiError, problem: ReadProblem.Network);
            return (process.ExitCode, response);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    // 標準エラーの先頭だけで一時的な通信失敗を判別し、内容は記録・表示しない。
    internal static async Task<bool> DrainErrorAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[2048];
        int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        await stream.CopyToAsync(Stream.Null, token);
        if (count == 0) return false;
        var message = Encoding.UTF8.GetString(buffer, 0, count);
        return message.Contains("i/o timeout", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("TLS handshake timeout", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("connection reset by peer", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("forcibly closed by the remote host", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ApiFailure(ReadStatus status, DateTimeOffset? retryAt = null, int httpStatus = 0,
        ReadProblem problem = ReadProblem.None)
        : Exception
    {
        public ReadStatus Status => status;
        public DateTimeOffset? RetryAt => retryAt;
        public int HttpStatus => httpStatus;
        public ReadProblem Problem => problem;
    }

    private Task<ApiRead<T>> ReadAsync<T>(RepositoryKey repository,
        Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) where T : class =>
        ReadAsync(token =>
        {
            CheckRepository(repository);
            return read(token);
        }, cancellationToken);

    // タイムアウトはページ単位でリセットしない。
    private async Task<ApiRead<T>> ReadAsync<T>(
        Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(ReadStatus.Complete, await read(timeout.Token));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(ReadStatus.ApiError) { Problem = ReadProblem.Timeout };
        }
        catch (ApiFailure error)
        {
            return new(error.Status, RetryAfterUtc: error.RetryAt)
                { Problem = error.Problem, HttpStatus = error.HttpStatus };
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or
            InvalidOperationException or FormatException or OverflowException)
        {
            return new(ReadStatus.Incomplete);
        }
    }

    private void CheckRepository(RepositoryKey repository)
    {
        if (!string.Equals(repository.Host, _host, StringComparison.OrdinalIgnoreCase) ||
            repository.Repository.Split('/') is not [var owner, var name] ||
            !IsSegment(owner) || !IsSegment(name))
            throw new ApiFailure(ReadStatus.ApiError);
    }

    private static bool IsSegment(string segment) =>
        segment is not ("" or "." or "..") &&
        segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    private static string WorkflowEndpoint(WorkflowTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.Ref) || target.Ref.Any(char.IsControl) ||
            target.Ref.Contains("..", StringComparison.Ordinal) ||
            target.Ref.Split('/').Any(part => part.Length == 0 || part.StartsWith('.')) ||
            string.IsNullOrWhiteSpace(target.Workflow) || target.Workflow is "." or ".." ||
            target.Workflow.IndexOfAny(['/', '\\']) != -1)
            throw new ApiFailure(ReadStatus.ApiError);
        return $"repos/{target.Repository.Repository}/actions/workflows/{Uri.EscapeDataString(target.Workflow)}";
    }

    // 画面での候補取得だけが利用する。失敗した GET に限定し、元のタイムアウトを引き継ぐ。
    private async Task<JsonElement> LookupRequestAsync(string path, CancellationToken token)
    {
        try { return await RequestAsync(path, token); }
        catch (ApiFailure error) when (error.Status == ReadStatus.ApiError &&
            (error.Problem == ReadProblem.Network || error.HttpStatus is 408 or 500 or 502 or 503 or 504))
        {
            await Task.Delay(500, token);
            return await RequestAsync(path, token);
        }
    }

    private async Task<JsonElement> RequestAsync(string path, CancellationToken token, byte[]? input = null,
        Action<string>? readLink = null, string? method = null, int expectedStatus = 200)
    {
        var command = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
            ArgumentList =
            {
                "api", "--hostname", _host, "--include", "--method", method ?? (input == null ? "GET" : "POST"),
                "--header", "Accept: application/vnd.github+json",
                "--header", "X-GitHub-Api-Version: 2026-03-10", path
            }
        };
        command.Environment.Remove("GH_DEBUG");
        command.Environment["GH_PROMPT_DISABLED"] = "1";
        command.Environment["NO_COLOR"] = "1";
        if (input != null)
        {
            command.ArgumentList.Add("--input");
            command.ArgumentList.Add("-");
        }

        int exitCode;
        string output;
        try
        {
            (exitCode, output) = await _execute(command, input, token);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            throw new ApiFailure(ReadStatus.ApiError, problem: ReadProblem.CliUnavailable);
        }

        using var reader = new StringReader(output);
        if (reader.ReadLine()?.Split(' ', 3) is not [var protocol, var code, ..] ||
            !protocol.StartsWith("HTTP/", StringComparison.Ordinal) || !int.TryParse(code, out var status))
            throw new ApiFailure(exitCode == 4 ? ReadStatus.AuthError : ReadStatus.ApiError,
                problem: ReadProblem.NoResponse);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { Length: > 0 } line)
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon]] = line[(colon + 1)..].Trim();
                if (line[..colon].Equals("Link", StringComparison.OrdinalIgnoreCase))
                    readLink?.Invoke(line[(colon + 1)..].Trim());
            }
        }
        var body = reader.ReadToEnd();
        if (status != expectedStatus)
            throw Failure(status, headers, body);
        if (exitCode != 0)
            throw new ApiFailure(ReadStatus.ApiError, httpStatus: status);
        return JsonElement.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    private ApiFailure Failure(int status, Dictionary<string, string> headers, string body)
    {
        if (status == 429 || status == 403 && (headers.ContainsKey("Retry-After") ||
            headers.GetValueOrDefault("X-RateLimit-Remaining") == "0" ||
            body.Contains("rate limit", StringComparison.OrdinalIgnoreCase)))
        {
            var now = _clock.GetUtcNow();
            var retry = int.TryParse(headers.GetValueOrDefault("Retry-After"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                ? now.AddSeconds(seconds) : now.AddMinutes(1);
            if (headers.GetValueOrDefault("X-RateLimit-Remaining") == "0" &&
                long.TryParse(headers.GetValueOrDefault("X-RateLimit-Reset"), out var reset) &&
                reset > now.ToUnixTimeSeconds() && reset <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            {
                var utc = DateTimeOffset.FromUnixTimeSeconds(reset);
                if (utc > retry || seconds <= 0)
                    retry = utc;
            }
            return new(ReadStatus.RateLimited, retry, status);
        }
        return new(status switch
        {
            401 => ReadStatus.AuthError,
            403 => ReadStatus.PermissionDenied,
            404 => ReadStatus.NotFound,
            _ => ReadStatus.ApiError
        }, httpStatus: status);
    }

    public async Task<DispatchResponse> DispatchAsync(ScheduleDefinition schedule, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        cancellationToken.ThrowIfCancellationRequested();
        var target = schedule.Target;
        string path;
        try
        {
            CheckRepository(target.Repository);
            path = WorkflowEndpoint(target) + "/dispatches";
        }
        catch (ApiFailure)
        {
            return new(DispatchStatus.Rejected, Reason: DecisionReason.Rejected);
        }

        if (!ValidPayload(schedule.Inputs))
            return new(DispatchStatus.Rejected, Reason: DecisionReason.Rejected);

        var input = JsonSerializer.SerializeToUtf8Bytes(new { @ref = target.Ref, inputs = schedule.Inputs });
        try
        {
            // 予約を保存した呼び出し元だけが一度送信する。ここでは再試行しない。
            var response = await RequestAsync(path, timeout.Token, input);
            if (response.ValueKind == JsonValueKind.Object &&
                response.TryGetProperty("workflow_run_id", out var id) && id.ValueKind == JsonValueKind.Number &&
                id.TryGetInt64(out var runId) && runId > 0)
                return new(DispatchStatus.Accepted, runId, DecisionReason.Accepted);
            return new(DispatchStatus.Unknown, Reason: DecisionReason.MissingRunId);
        }
        catch (ApiFailure error) when (error.HttpStatus is 400 or 401 or 403 or 404 or 405 or 409 or 422 or 429)
        {
            return new(DispatchStatus.Rejected, Reason: error.Status switch
            {
                ReadStatus.AuthError => DecisionReason.AuthenticationFailed,
                ReadStatus.PermissionDenied => DecisionReason.PermissionDenied,
                ReadStatus.RateLimited => DecisionReason.RateLimited,
                _ => DecisionReason.Rejected
            }, RetryAfterUtc: error.RetryAt);
        }
        catch (ApiFailure error) when (error.HttpStatus is >= 200 and < 300)
        {
            return new(DispatchStatus.Unknown, Reason: DecisionReason.MissingRunId);
        }
        catch (Exception error) when (error is OperationCanceledException or ApiFailure or JsonException)
        {
            return new(DispatchStatus.Unknown, Reason: DecisionReason.ResponseLost);
        }
    }
}
