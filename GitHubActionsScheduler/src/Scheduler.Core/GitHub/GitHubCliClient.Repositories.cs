using Scheduler.Core.Contracts;

namespace Scheduler.Core.GitHub;

public sealed partial class GitHubCliClient
{
    public string ApprovedHost => _host;

    public Task<ApiRead<IReadOnlyList<string>>> ListRepositoriesAsync(
        string host, string owner, CancellationToken cancellationToken) =>
        ReadAsync<IReadOnlyList<string>>(async token =>
        {
            if (!string.Equals(host, _host, StringComparison.OrdinalIgnoreCase) || !IsSegment(owner))
                throw new ApiFailure(ReadStatus.ApiError);

            // users/{owner}/repos は公開分のみ。本人と組織では閲覧できる非公開分も取得する。
            var login = Required(await RequestAsync("user", token), "login");
            var endpoint = "user/repos?affiliation=owner";
            if (!owner.Equals(login, StringComparison.OrdinalIgnoreCase))
            {
                var profile = await RequestAsync($"users/{owner}", token);
                endpoint = Required(profile, "type") switch
                {
                    "Organization" => $"orgs/{owner}/repos?type=all",
                    "User" => $"users/{owner}/repos?type=owner",
                    _ => throw new ApiFailure(ReadStatus.Incomplete)
                };
            }

            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var page = 1; ; page++)
            {
                token.ThrowIfCancellationRequested();
                var rows = await RequestAsync($"{endpoint}&sort=full_name&per_page=100&page={page}", token);
                foreach (var row in rows.EnumerateArray())
                {
                    if (Required(row, "full_name").Split('/') is not [var actualOwner, var name] ||
                        !actualOwner.Equals(owner, StringComparison.OrdinalIgnoreCase) ||
                        !IsSegment(name) || name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ||
                        !names.Add(name))
                        throw new ApiFailure(ReadStatus.Incomplete);
                }
                if (rows.GetArrayLength() < 100)
                    return names.ToArray();
            }
        }, cancellationToken);
}
