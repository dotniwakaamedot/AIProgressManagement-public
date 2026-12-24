using System.Text.Json;

// gh api --include を模擬する。外部接続は行わず、固定の GET 以外は受け付けない。
if (args is not ["api", "--hostname", "github.com", "--include", "--method", "GET",
        "--header", "X-GitHub-Api-Version: 2026-03-10", var path] ||
    path.Split('/') is not ["repos", "demo", var scenario, "actions", "workflows", "codex-issues.yml", var query] ||
    query is not ("runs?per_page=100&page=1" or "runs?per_page=100&page=2"))
    return 1;

bool first = query.EndsWith("page=1");
bool multiple = scenario is "two-pages" or "missing-next";
int count = multiple && first ? 100 : 1;
Console.WriteLine("HTTP/2.0 200 OK");
Console.WriteLine("Content-Type: application/json");
if (first && scenario is "two-pages" or "extra-next")
    Console.WriteLine("link: <https://api.github.com/demo?page=2>; rel=\"last\", <https://api.github.com/demo?page=2>; rel=\"next\"");
if (!first) Console.WriteLine("Link: <https://api.github.com/demo?page=1>; rel=\"prev\"");
Console.WriteLine();
Console.WriteLine(JsonSerializer.Serialize(new
{
    total_count = multiple ? 101 : 1,
    workflow_runs = Enumerable.Range(1, count).Select(i => new
    {
        id = first ? i : 101,
        repository = new { full_name = "demo/" + scenario },
        @event = "workflow_dispatch", path = ".github/workflows/codex-issues.yml", head_branch = "main",
        display_title = first && i == 1 ? "codex-targeted 42 12345678-1234-4123-8123-123456789abc" : "other",
        run_attempt = 1, status = "queued", conclusion = (string?)null
    })
}));
return 0;
