using System.Text.Json;
using Scheduler.Core.Contracts;

namespace Scheduler.Core.GitHub;

public sealed partial class GitHubCliClient
{
    internal Task<ApiRead<KanbanResponse>> AddIssueLabelsAsync(RepositoryKey repository,
        int number, string[] names, CancellationToken token) =>
        ChangeLabels(repository, token, () =>
        {
            if (number <= 0 || names.Length == 0 || names.Any(string.IsNullOrWhiteSpace))
                throw new ApiFailure(ReadStatus.ApiError);
            return ("POST", $"issues/{number}/labels", new { labels = names }, 200);
        });

    internal Task<ApiRead<KanbanResponse>> RemoveIssueLabelAsync(RepositoryKey repository,
        int number, string name, CancellationToken token) =>
        ChangeLabels(repository, token, () =>
        {
            if (number <= 0) throw new ApiFailure(ReadStatus.ApiError);
            return ("DELETE", $"issues/{number}/labels/{LabelSegment(name)}", null, 200);
        });

    internal Task<ApiRead<KanbanResponse>> SaveRepositoryLabelAsync(RepositoryKey repository,
        string? originalName, string name, string color, CancellationToken token) =>
        ChangeLabels(repository, token, () => originalName == null
            ? ("POST", "labels", new { name, color }, 201)
            : ("PATCH", $"labels/{LabelSegment(originalName)}", new { new_name = name, color }, 200));

    private static string LabelSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Any(char.IsControl))
            throw new ApiFailure(ReadStatus.ApiError);
        return Uri.EscapeDataString(name);
    }

    // 一括置換や自動再送を行わない。名前を含む本文は引数に展開しない。
    private Task<ApiRead<KanbanResponse>> ChangeLabels(RepositoryKey repository, CancellationToken token,
        Func<(string Method, string Path, object? Payload, int Status)> operation) =>
        ReadAsync<KanbanResponse>(repository, async ct =>
        {
            if (_host != "github.com") throw new ApiFailure(ReadStatus.ApiError);
            var (method, path, payload, status) = operation();
            byte[]? input = payload == null ? null : JsonSerializer.SerializeToUtf8Bytes(payload);
            return new(await RequestAsync($"repos/{repository.Repository}/{path}", ct, input,
                method: method, expectedStatus: status));
        }, token);
}
