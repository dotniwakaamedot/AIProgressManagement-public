using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kanban.Read.Tests;

public partial class LabelEditorTests
{
    private const string Config = """
        {"version":1,"skills":[{"name":"docs-update","check":"docs-update"},
        {"name":"guide","check":"docs-update"},{"name":"no-label","check":"docs-update"}]}
        """;

    private sealed partial class Server
    {
        private readonly Dictionary<string, object> Git = [];
        private string head = "";
        public bool Restart, Offline;

        private object Branches()
        {
            if (Offline) throw new IOException();
            var branches = new List<object> { new { name = "other" }, new { name = "main", commit = new { sha = head } } };
            if (Branch) branches.Add(new { name = "codex/issue-8" });
            return branches;
        }

        public Server Commit(string? config = Config, string? definition = "手順", string mode = "100644",
            string path = "examples.txt", byte[]? extra = null, bool truncated = false, string name = "docs-update")
        {
            Names[8] = $"skill:{name}";
            Names[9] = "skill:guide";
            Names[10] = "Skill:unlisted";

            string NextSha() => (Git.Count + 1).ToString("x40");
            object File(string path, byte[] bytes, string mode = "100644")
            {
                string sha = NextSha();
                Git[Root + "/git/blobs/" + sha] = new { sha, size = bytes.Length,
                    encoding = "base64", content = Convert.ToBase64String(bytes) };
                return new { sha, path, mode, size = bytes.Length, type = "blob" };
            }
            object Dir(string path, params object[] tree)
            {
                string sha = NextSha();
                Git[Root + "/git/trees/" + sha] = new { sha, tree, truncated };
                return new { sha, path, mode = "040000", type = "tree" };
            }
            var settings = config == null ? Dir(".github") :
                Dir(".github", File("codex-issue-skills.json", Encoding.UTF8.GetBytes(config)));
            var docs = definition == null ? Dir(name) :
                Dir(name, File("SKILL.md", Encoding.UTF8.GetBytes(definition)),
                    Dir("references", File(path, extra ?? "例"u8.ToArray(), mode)));
            var guide = Dir("guide", File("SKILL.md", "Guide"u8.ToArray()));
            var tree = Dir("", settings, Dir(".agents", Dir("skills", docs, guide)));
            head = NextSha();
            Git[Root + "/git/commits/" + head] = new { sha = head, tree };
            return this;
        }
    }

    [TestMethod]
    [DataRow("ai-workflow")]
    [DataRow("issue-goal")]
    [DataRow("verification-review")]
    public async Task HarnessChoicesRequireMatchingChecksAndCanBeSaved(string name)
    {
        var config = $$$"""{"version":1,"skills":[{"name":"{{{name}}}","check":"{{{name}}}"}]}""";
        var server = new Server().Commit(config, name: name);
        var editor = server.Editor();
        var session = await editor.OpenAsync(8, "tester");
        Assert.AreEqual($"skill:{name}", session.Skills.Single().Name);
        Assert.IsTrue((await editor.SaveAsync(session, session.Current.Select(l => l.Id).Append(8L).ToArray())).Success);
        Assert.AreEqual($"skill:{name}", (await editor.OpenAsync(8, "tester")).Current.Single(l => l.IsSkill).Name);

        foreach (var mismatch in new[] { "docs-update", "ai-workflow", "verification-review" }.Except([name]))
        {
            var wrong = config.Replace($"\"check\":\"{name}\"", $"\"check\":\"{mismatch}\"");
            var invalid = await new Server().Commit(wrong, name: name).Editor().OpenAsync(8, "tester");
            Assert.IsNotNull(invalid.SkillError);
            Assert.AreEqual(0, invalid.Skills.Count);
        }
    }

    [TestMethod]
    public async Task SkillSelectionReplacementAndRemovalPreserveOtherLabels()
    {
        foreach (var role in new[] { "write", "admin", "maintain" })
        {
            var server = new Server { Role = role }.Commit();
            server.Applied.UnionWith([1, 3, 4]);
            var editor = server.Editor();
            var session = await editor.OpenAsync(8, "tester");
            CollectionAssert.AreEqual(new long[] { 8, 9 }, session.Skills.Select(l => l.Id).ToArray());
            Assert.IsFalse((await editor.SaveAsync(session, [1, 3, 4, 8, 9])).Success);
            Assert.IsFalse((await editor.SaveAsync(session, [1, 3, 4, 10])).Success);
            Assert.AreEqual(0, server.Writes.Count);
            Assert.IsTrue((await editor.SaveAsync(session, [1, 3, 4, 8])).Success);
            session = await editor.OpenAsync(8, "tester");
            Assert.AreEqual("skill:docs-update", session.Current.Single(l => l.IsSkill).Name);
            Assert.IsTrue((await editor.SaveAsync(session, [1, 3, 4, 9])).Success);
            session = await editor.OpenAsync(8, "tester");
            Assert.AreEqual("skill:guide", session.Current.Single(l => l.IsSkill).Name);
            Assert.IsTrue((await editor.SaveAsync(session, [1, 3, 4])).Success);
            Assert.IsTrue(server.Applied.SetEquals([1, 3, 4]));
            CollectionAssert.AreEqual(new[] { $"POST {Root}/issues/8/labels", $"POST {Root}/issues/8/labels",
                $"DELETE {Root}/issues/8/labels/skill%3Adocs-update", $"DELETE {Root}/issues/8/labels/skill%3Aguide" },
                server.Writes);
        }
    }

    [TestMethod]
    public async Task MissingConfigurationAndInvalidBundlesAreNotNetworkErrors()
    {
        var none = await new Server().Commit(config: null).Editor().OpenAsync(8, "tester");
        Assert.IsNull(none.SkillError);
        Assert.AreEqual(0, none.Skills.Count);
        foreach (var server in new[] { new Server().Commit(definition: null), new Server().Commit(definition: " \n"),
            new Server().Commit(definition: "\uFEFF "), new Server().Commit(mode: "120000"),
            new Server().Commit(path: "../other"), new Server().Commit(extra: [0]),
            new Server().Commit(extra: [0xff]), new Server().Commit(extra: new byte[65536]) })
        {
            var session = await server.Editor().OpenAsync(8, "tester");
            Assert.IsNull(session.SkillError);
            Assert.AreEqual("skill:guide", session.Skills.Single().Name);
        }
    }

    [TestMethod]
    public async Task InvalidConfigurationOrFailedReadsDoNotEraseExistingSkills()
    {
        foreach (var server in new[] {
            new Server().Commit("{"), new Server().Commit(Config.Replace("1,", "1.0,")),
            new Server().Commit(Config.Replace("guide", "docs-update")),
            new Server().Commit(Config.Replace("guide", "Guide")),
            new Server().Commit(Config.Replace("guide", "a--b")),
            new Server().Commit(Config.Replace("1,", "1,\"version\":1,")),
            new Server().Commit(Config.Replace("1,", "1,\"extra\":1,")),
            new Server().Commit(Config.Replace("\"check\":\"docs-update\"", "\"check\":\"unknown\"")),
            new Server().Commit(truncated: true), new Server { Offline = true }.Commit() })
        {
            server.Applied.UnionWith([8, 10]);
            var editor = server.Editor();
            var session = await editor.OpenAsync(8, "tester");
            Assert.AreEqual(0, session.Skills.Count);
            Assert.IsNotNull(session.SkillError);
            if (server.Offline) StringAssert.Contains(session.SkillError, "取得");
            Assert.IsTrue((await editor.SaveAsync(session, [3, 8, 10])).Success);
            Assert.IsTrue(server.Applied.SetEquals([3, 8, 10]));
        }
    }

    [TestMethod]
    public async Task RecheckPermissionAndCurrentAllowlistAndProtectBothNames()
    {
        var server = new Server { Role = "triage" }.Commit();
        var editor = server.Editor();
        var session = await editor.OpenAsync(8, "tester");
        Assert.IsFalse((await editor.SaveAsync(session, [8])).Success);
        server.Applied.Add(8);
        session = await editor.OpenAsync(8, "tester");
        Assert.IsFalse((await editor.SaveAsync(session, [])).Success);
        Assert.IsFalse((await editor.SaveAsync(session, [9])).Success);
        server.Role = "write";
        session = await editor.OpenAsync(8, "tester");
        Assert.IsFalse((await editor.ManageAsync(session, 3, "SKILL:new", "000000")).Success);
        Assert.IsFalse((await editor.ManageAsync(session, 8, "other", "000000")).Success);
        Assert.IsFalse((await editor.ManageAsync(session, 8, "skill:new", "000000")).Success);
        server.Commit(Config.Replace("guide", "different"));
        Assert.IsFalse((await editor.SaveAsync(session, [9])).Success);
        Assert.AreEqual(0, server.Writes.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LostAdditionOrScheduledClaimStopsBeforeRemovalAndCanRecover(bool lost)
    {
        var server = new Server { LoseResponse = lost ? 1 : 0 }.Commit();
        server.Applied.UnionWith([1, 8]);
        if (!lost) server.BeforeWrite = () => server.Applied.Add(2);
        var editor = server.Editor();
        var session = await editor.OpenAsync(8, "tester");
        Assert.IsFalse((await editor.SaveAsync(session, [1, 9])).Success);
        Assert.AreEqual(1, server.Writes.Count);
        Assert.IsTrue(server.Applied.IsSupersetOf([1, 8, 9]));
        server.BeforeWrite = null;
        server.Applied.Add(2);
        server.Result = """
            失敗・確認待ち

            | ジョブ | Actions の結果 | 処理結果 |
            | --- | --- | --- |
            | preflight | success | clear |
            | implement | success | multiple |
            | publish | skipped |  |

            Actions 実行で失敗したジョブのログやスキップの理由を確認してください。事前確認で停止した場合は、ブランチ `codex/issue-8` と既存 PR を確認してください。

            スキル（指定を確認してください） 複数の指定があります。ラベルを再取得し、指定を一つに絞ってください。

            `ai-needs-review` は保留のままです。

            再実行する場合は、原因を解消し、実行中のジョブと対象 Issue の既存 PR・作業ブランチがないことを確認してください。次に `ai-ready` を付けた状態で `ai-needs-review` を外し、このワークフローを再度手動実行してください。

            この Issue のみ保留し、記録成功後は件数上限まで選定を続けます。
            """;
        var reader = new BoardReader(server.Client(), new("github.com", Repo));
        async Task<IssueCard> ReadCard() => (await reader.RefreshAsync()).Data!.Cards.Single();
        var held = await ReadCard();
        Assert.AreEqual("failure", held.Current?.Result);
        StringAssert.EndsWith(held.Current!.ResultLink!.AbsoluteUri, "#issuecomment-82");
        Assert.IsTrue(held.Facts.Held);
        session = await editor.OpenAsync(8, "tester");
        StringAssert.Contains(session.HoldReason, "失敗・確認待ち");
        Assert.IsTrue((await editor.SaveAsync(session, [1, 2, 9])).Success);
        session = await editor.OpenAsync(8, "tester");
        server.Status = "in_progress";
        Assert.IsFalse((await editor.SaveAsync(session, [1, 9])).Success);
        server.Status = "completed";
        server.Pr = true;
        Assert.IsFalse((await editor.SaveAsync(session, [1, 9])).Success);
        server.Pr = false;
        server.Branch = true;
        Assert.IsFalse((await editor.SaveAsync(session, [1, 9])).Success);
        server.Branch = false;
        Assert.IsTrue((await editor.SaveAsync(session, [1, 9])).Success);
        StringAssert.StartsWith((await ReadCard()).AutomaticSelection, "候補");
        Assert.AreEqual(3, server.Writes.Count);
        server.Restart = true;
        server.Applied.Add(2);
        var restarted = await ReadCard();
        Assert.AreEqual(14L, restarted.Current?.Id);
        Assert.AreEqual("checking", restarted.Current?.State);
        Assert.IsTrue(restarted.Facts.Held);
        Assert.AreEqual("skill:guide", restarted.Labels.Single(l => l.IsSkill).Name);
    }
}
