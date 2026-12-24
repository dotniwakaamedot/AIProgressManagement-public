using System.Runtime.CompilerServices;
using System.Text.Json;
using Scheduler.Core.Contracts;

[assembly: InternalsVisibleTo("Kanban.Read")]
[assembly: InternalsVisibleTo("Kanban.Read.Tests")]
[assembly: InternalsVisibleTo("Kanban.GUI.Tests")]

namespace Scheduler.Core.GitHub;

internal sealed record KanbanResponse(JsonElement Root, string? Link = null);

public sealed partial class GitHubCliClient
{
    // パスは BoardReader の固定エンドポイントから構成する。応答の URL はたどらない。
    internal Task<ApiRead<KanbanResponse>> ReadKanbanAsync(
        RepositoryKey repository, string path, CancellationToken token) =>
        ReadAsync<KanbanResponse>(repository, async ct =>
        {
            if (_host != "github.com" ||
                (path != "user" && path != $"repos/{repository.Repository}" &&
                 !path.StartsWith($"repos/{repository.Repository}/", StringComparison.Ordinal)) ||
                path.Contains("..", StringComparison.Ordinal) || path.IndexOfAny(['\\', '%', '#']) >= 0 ||
                path.Any(char.IsControl))
                throw new ApiFailure(ReadStatus.ApiError);
            string? link = null;
            var root = await RequestAsync(path, ct, readLink: value =>
                link = link == null ? value : link + "," + value);
            return new(root, link);
        }, token);

    // updated_at はコメントでも更新されるため、本文編集による再評価のみ読み取りクエリで確認する。
    internal Task<ApiRead<KanbanResponse>> ReadKanbanEditAsync(
        RepositoryKey repository, int number, CancellationToken token) =>
        ReadAsync<KanbanResponse>(repository, async ct =>
        {
            if (_host != "github.com" || number <= 0)
                throw new ApiFailure(ReadStatus.ApiError);
            var names = repository.Repository.Split('/');
            var input = JsonSerializer.SerializeToUtf8Bytes(new
            {
                query = "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){" +
                        "issue(number:$number){body lastEditedAt editor{__typename}}}}",
                variables = new { owner = names[0], name = names[1], number }
            });
            var response = await RequestAsync("graphql", ct, input);
            if (response.TryGetProperty("errors", out _))
                throw new ApiFailure(ReadStatus.Incomplete);
            return new(response.GetProperty("data").GetProperty("repository").GetProperty("issue"));
        }, token);
}
