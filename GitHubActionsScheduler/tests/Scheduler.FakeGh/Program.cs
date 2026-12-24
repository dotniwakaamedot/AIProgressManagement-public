using System.Text;
using System.Text.Json;

// Dispatcher の子プロセスとして、指定された試験ディレクトリだけで受理・応答を模擬する。
var directory = Environment.GetEnvironmentVariable("FAKE_GH_DIRECTORY");
if (directory is null || args is not ["api", "--hostname", "example.invalid", "--include",
    "--method", var method, "--header", _, "--header", _, var path, ..])
    return 1;

string Marker(string name) => Path.Combine(directory, name);
var input = Console.In.ReadToEnd();
File.AppendAllText(Marker("calls"), $"{method} {path}\n");
const string secret = "FakeCliSecret-9c02";
Console.Error.WriteLine(secret);
int Respond(int status, object response)
{
    Console.WriteLine($"HTTP/2 {status}");
    if (status == 429)
        Console.WriteLine("Retry-After: 3600");
    Console.WriteLine();
    Console.WriteLine(JsonSerializer.Serialize(response));
    return status == 200 ? 0 : 1;
}

if (File.Exists(Marker("limited")))
    return Respond(429, new { message = secret });
if (File.Exists(Marker("unauthorized")))
    return Respond(401, new { message = secret });
if (path.StartsWith("repos/org/A/") && File.Exists(Marker("denied")))
    return Respond(403, new { message = secret });

if (method == "POST")
{
    using var payload = JsonDocument.Parse(input);
    if (!path.EndsWith("/actions/workflows/ci.yml/dispatches") ||
        payload.RootElement.GetProperty("ref").GetString() != "main" || File.Exists(Marker("reject")))
        return Respond(422, new { message = secret });

    // 応答が届く前に Dispatcher を終了できるよう、受理だけを先に確定させる。
    File.WriteAllText(Marker("accepted"), DateTimeOffset.UtcNow.ToString("O"));
    if (File.Exists(Marker("hold")))
        SpinWait.SpinUntil(() => !File.Exists(Marker("hold")), TimeSpan.FromSeconds(30));
    if (File.Exists(Marker("missing-id")))
        return Respond(200, new { });
    return Respond(200, new { workflow_run_id = 42 });
}

const string workflow = ".github/workflows/ci.yml";
var run = new
{
    id = 42, path = workflow, head_branch = "main", status = "completed", conclusion = (string?)"success",
    created_at = File.Exists(Marker("accepted")) ? File.ReadAllText(Marker("accepted")) : null,
    @event = "workflow_dispatch"
};
return path.Split('?')[0] switch
{
    "user" => Respond(200, new { login = "test-user" }),
    "users/org" => Respond(200, new { type = "Organization" }),
    "orgs/org/repos" => Respond(200, new[] { new { full_name = "org/A" }, new { full_name = "org/B" } }),
    "repos/org/A" => Respond(200, new { full_name = "org/A", default_branch = "main" }),
    "repos/org/A/actions/workflows/ci.yml" => Respond(200, new { path = workflow, state = "active" }),
    "repos/org/A/contents/" + workflow => Respond(200, new
    {
        path = workflow, encoding = "base64",
        content = Convert.ToBase64String(Encoding.UTF8.GetBytes("on: workflow_dispatch"))
    }),
    "repos/org/A/git/ref/heads/main" => Respond(200, new { @ref = "refs/heads/main" }),
    "repos/org/A/actions/runs" when File.Exists(Marker("busy")) =>
        Respond(200, new { total_count = 1, workflow_runs = new[] { run with
            { status = "in_progress", created_at = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"), conclusion = (string?)null } } }),
    "repos/org/A/actions/runs" or "repos/org/B/actions/runs" =>
        Respond(200, new { total_count = 0, workflow_runs = Array.Empty<object>() }),
    "repos/org/A/actions/runs/42" => Respond(200, run),
    "repos/org/A/actions/workflows/ci.yml/runs" => Respond(200, new { total_count = 1, workflow_runs = new[] { run } }),
    "repos/org/A/actions/runs/42/jobs" when File.Exists(Marker("busy")) =>
        Respond(200, new { total_count = 1, jobs = new[] { new { id = 7, run_id = 42, status = "in_progress" } } }),
    "repos/org/A/actions/runs/42/jobs" => Respond(200, new { total_count = 0, jobs = Array.Empty<object>() }),
    _ => Respond(404, new { message = secret })
};
