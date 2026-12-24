using Scheduler.Core.Contracts;
using YamlDotNet.RepresentationModel;

namespace Scheduler.Core.GitHub;

public sealed partial class GitHubCliClient
{
    private async Task<string> DefaultBranchAsync(RepositoryKey key, CancellationToken token, bool lookup = false)
    {
        var path = $"repos/{key.Repository}";
        var info = lookup ? await LookupRequestAsync(path, token) : await RequestAsync(path, token);
        if (!key.Repository.Equals(Required(info, "full_name"), StringComparison.OrdinalIgnoreCase))
            throw new ApiFailure(ReadStatus.Incomplete);
        return Required(info, "default_branch");
    }

    public Task<ApiRead<ScheduleOptions>> GetScheduleOptionsAsync(RepositoryKey repository, CancellationToken token) =>
        ReadAsync(repository, async ct =>
        {
            var branch = await DefaultBranchAsync(repository, ct, lookup: true);
            var path = $"repos/{repository.Repository}";
            const string prefix = ".github/workflows/";
            var workflows = new List<WorkflowOption>();
            foreach (var row in await PagesAsync($"{path}/actions/workflows", "workflows", ct, lookup: true))
            {
                var file = Required(row, "path");
                if (Required(row, "state") != "active" || !file.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                file = file[prefix.Length..];
                if (!IsWorkflowFile(file)) continue;
                workflows.Add(new(file, Required(row, "name")));
            }

            var refs = new List<RefOption>();
            foreach (var kind in new[] { "branches", "tags" })
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                for (int page = 1; ; page++)
                {
                    ct.ThrowIfCancellationRequested();
                    var rows = await LookupRequestAsync($"{path}/{kind}?per_page=100&page={page}", ct);
                    foreach (var row in rows.EnumerateArray())
                    {
                        var name = Required(row, "name");
                        if (!names.Add(name)) throw new ApiFailure(ReadStatus.Incomplete);
                        refs.Add(new(name, kind == "tags"));
                    }
                    if (rows.GetArrayLength() < 100) break;
                }
            }
            return new ScheduleOptions(branch, workflows.OrderBy(w => w.File, StringComparer.Ordinal).ToArray(), refs);
        }, token);

    public static bool IsWorkflowFile(string file) =>
        file.Length > 0 && file == file.Trim() && !file.StartsWith('-') && !file.Any(char.IsControl) &&
        file.IndexOfAny(['/', '\\']) < 0 &&
        (file.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) ||
         file.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase));

    // 選択されたファイルだけを取得する。既定ブランチと指定した ref の両方を確認する。
    public Task<ApiRead<DispatchForm>> GetDispatchFormAsync(WorkflowTarget target, CancellationToken token) =>
        ReadAsync(target.Repository, async ct =>
        {
            _ = WorkflowEndpoint(target);
            if (!IsWorkflowFile(target.Workflow)) throw new ApiFailure(ReadStatus.ApiError);
            var branch = await DefaultBranchAsync(target.Repository, ct, lookup: true);
            var path = $"repos/{target.Repository.Repository}";
            var workflow = await ReadDefinitionAsync(path, target.Workflow, branch, ct, lookup: true);
            var scheduled = Field(workflow, "on") is YamlMappingNode events && events.Children.ContainsKey("schedule");
            if (DispatchTrigger(workflow) == null) return new DispatchForm(false, scheduled, []);
            if (target.Ref != branch)
                workflow = await ReadDefinitionAsync(path, target.Workflow, target.Ref, ct, lookup: true);
            var trigger = DispatchTrigger(workflow);
            if (trigger == null) return new DispatchForm(false, scheduled, []);
            if (trigger is not YamlMappingNode dispatch || Field(dispatch, "inputs") == null)
                return new DispatchForm(true, scheduled, []);
            if (Field(dispatch, "inputs") is not YamlMappingNode definitions || definitions.Children.Count > 25)
                throw new ApiFailure(ReadStatus.Incomplete);

            var inputs = new List<DispatchInput>();
            string[]? environments = null;
            foreach (var (key, definition) in definitions)
            {
                if (key is not YamlScalarNode { Value: { } name } || definition is not YamlMappingNode spec)
                    throw new ApiFailure(ReadStatus.Incomplete);
                var type = (Field(spec, "type") as YamlScalarNode)?.Value ?? "string";
                var required = string.Equals((Field(spec, "required") as YamlScalarNode)?.Value,
                    "true", StringComparison.OrdinalIgnoreCase);
                string[] options = [];
                if (type == "choice" && Field(spec, "options") is YamlSequenceNode choices)
                    options = choices.Children.OfType<YamlScalarNode>().Select(c => c.Value ?? "").ToArray();
                else if (type == "boolean")
                    options = ["true", "false"];
                else if (type == "environment")
                {
                    environments ??= (await PagesAsync($"{path}/environments", "environments", ct, lookup: true))
                        .Select(row => Required(row, "name")).ToArray();
                    options = environments;
                }
                inputs.Add(new(name, type, required, spec.Children.ContainsKey("default"), options));
            }
            return new DispatchForm(true, scheduled, inputs);
        }, token);
}
