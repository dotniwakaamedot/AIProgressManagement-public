using System.Text;
using System.Text.Json;
using Scheduler.Core.Contracts;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Scheduler.Core.GitHub;

public sealed partial class GitHubCliClient
{
    public Task<ApiRead<ConnectionReport>> DiagnoseAsync(ScheduleDefinition schedule,
        CancellationToken cancellationToken) => ReadAsync(schedule.Target.Repository, async token =>
    {
        var target = schedule.Target;
        var endpoint = WorkflowEndpoint(target);
        var user = Required(await RequestAsync("user", token), "login");
        var repository = $"repos/{target.Repository.Repository}";
        var defaultBranch = await DefaultBranchAsync(target.Repository, token);
        var report = new ConnectionReport(_host, user, defaultBranch, CheckStatus.Unknown,
            CheckStatus.Unknown, CheckStatus.Unknown, CheckStatus.Unknown);

        var workflow = await RequestAsync(endpoint, token);
        var path = $".github/workflows/{target.Workflow}";
        if (Required(workflow, "path") != path || Required(workflow, "state") != "active")
            return report with { WorkflowEnabled = CheckStatus.Failed };

        var definition = await ReadDefinitionAsync(repository, target.Workflow, defaultBranch, token);
        if (DispatchTrigger(definition) == null)
            return report with { WorkflowEnabled = CheckStatus.Failed };

        report = report with { WorkflowEnabled = CheckStatus.Passed };
        if (!await RefExistsAsync(repository, target.Ref, token))
            return report with { RefExists = CheckStatus.Failed };

        if (target.Ref != defaultBranch)
            definition = await ReadDefinitionAsync(repository, target.Workflow, target.Ref, token);

        var trigger = DispatchTrigger(definition);
        // 読み取り成功では DispatchPermission は Unknown のまま。
        return report with
        {
            RefExists = CheckStatus.Passed,
            InputsValid = trigger != null && MatchesInputs(trigger, schedule.Inputs)
                ? CheckStatus.Passed : CheckStatus.Failed
        };
    }, cancellationToken);

    private async Task<bool> RefExistsAsync(string repository, string reference, CancellationToken token)
    {
        var escaped = string.Join('/', reference.Split('/').Select(Uri.EscapeDataString));
        foreach (var kind in new[] { "heads", "tags" })
        {
            try
            {
                var data = await RequestAsync($"{repository}/git/ref/{kind}/{escaped}", token);
                return Required(data, "ref") == $"refs/{kind}/{reference}";
            }
            catch (ApiFailure error) when (error.Status == ReadStatus.NotFound) { }
        }
        return false;
    }

    private async Task<YamlMappingNode> ReadDefinitionAsync(string repository, string workflow, string reference,
        CancellationToken token, bool lookup = false)
    {
        var url = $"{repository}/contents/.github/workflows/{Uri.EscapeDataString(workflow)}" +
            $"?ref={Uri.EscapeDataString(reference)}";
        var data = lookup ? await LookupRequestAsync(url, token) : await RequestAsync(url, token);
        if (Required(data, "encoding") != "base64" || Required(data, "path") != $".github/workflows/{workflow}")
            throw new ApiFailure(ReadStatus.Incomplete);
        var yaml = Encoding.UTF8.GetString(Convert.FromBase64String(Required(data, "content")));
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            return stream.Documents.Single().RootNode as YamlMappingNode
                ?? throw new ApiFailure(ReadStatus.Incomplete);
        }
        catch (YamlException)
        {
            throw new ApiFailure(ReadStatus.Incomplete);
        }
    }

    private static YamlNode? Field(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(key, out var node) ? node : null;

    private static YamlNode? DispatchTrigger(YamlMappingNode workflow)
    {
        const string name = "workflow_dispatch";
        return Field(workflow, "on") switch
        {
            YamlScalarNode { Value: name } scalar => scalar,
            YamlSequenceNode events => events.Children.FirstOrDefault(e => e is YamlScalarNode { Value: name }),
            YamlMappingNode events => Field(events, name),
            _ => null
        };
    }

    private static bool ValidPayload(IReadOnlyDictionary<string, JsonElement> inputs) =>
        inputs.Count <= 25 &&
        inputs.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && pair.Value.ValueKind is
            JsonValueKind.String or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number) &&
        JsonSerializer.Serialize(inputs).Length <= 65_535;

    private static bool MatchesInputs(YamlNode trigger, IReadOnlyDictionary<string, JsonElement> inputs)
    {
        if (!ValidPayload(inputs))
            return false;
        if (trigger is not YamlMappingNode map || !map.Children.TryGetValue("inputs", out var node))
            return inputs.Count == 0;
        if (node is not YamlMappingNode definitions || inputs.Keys.Any(k => !definitions.Children.ContainsKey(k)))
            return false;

        foreach (var (key, definition) in definitions.Children)
        {
            if (key is not YamlScalarNode { Value: { } name } || definition is not YamlMappingNode options)
                return false;
            if (!inputs.TryGetValue(name, out var supplied))
            {
                if (Field(options, "required") is YamlScalarNode required &&
                    string.Equals(required.Value, "true", StringComparison.OrdinalIgnoreCase) &&
                    !options.Children.ContainsKey("default"))
                    return false;
                continue;
            }
            var type = (Field(options, "type") as YamlScalarNode)?.Value ?? "string";
            var valid = type switch
            {
                "number" => supplied.ValueKind == JsonValueKind.Number,
                "boolean" => supplied.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "choice" => supplied.ValueKind == JsonValueKind.String &&
                    Field(options, "options") is YamlSequenceNode choices &&
                    choices.Children.OfType<YamlScalarNode>().Any(c => c.Value == supplied.GetString()),
                "environment" or "string" => supplied.ValueKind == JsonValueKind.String,
                _ => false
            };
            if (!valid)
                return false;
        }
        return true;
    }
}
