using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Kanban.Read;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kanban.GUI.Tests;

[STATestClass, DoNotParallelize]
public class LabelDialogTests
{
    private static readonly BoardLabel[] Labels =
    [
        new(1, "bug", "bbbbbb"), new(2, "ai-ready", "117733"),
        new(3, "priority:low", "0088ff"), new(4, "priority:high", "ff3344"),
        new(5, "ai-needs-review", "ff0000"), new(6, "追加", "eeeeee")
    ];

    private static readonly LabelSession Session = new("demo/tasks", 7, 42, 93, "user", 17, "write",
        Labels, Labels.Take(5).ToArray(), 1, "前回の実行が失敗");

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static readonly BoardLabel Docs = new(7, "skill:docs-update", "ffffff");
    private static readonly BoardLabel Guide = new(8, "skill:guide", "eeeeee");
    private static readonly BoardLabel Invalid = new(9, "SKILL:unknown", "ff0000");
    private static readonly LabelSession WithSkills = Session with
    {
        Catalog = [.. Labels, Docs, Guide, Invalid], Skills = [Guide, Docs],
        Current = [Labels[0], Labels[1], Labels[2], Docs]
    };

    [TestMethod]
    public void SkillSelectionShowsOnlyAllowedNamesAndWarnsBeforeSaving()
    {
        var dialog = new LabelDialog(WithSkills, false);
        try
        {
            var items = dialog.Skill.Items.Cast<ComboBoxItem>().Select(i => (string)i.Content).ToArray();
            CollectionAssert.AreEqual(new[] { "指定なし", "docs-update", "guide" }, items);
            Assert.AreEqual(1, dialog.Skill.SelectedIndex);
            Assert.IsFalse(dialog.Choices.Items.Cast<LabelDialog.Choice>().Any(c => c.Label.IsSkill));
            dialog.Skill.SelectedIndex = 2;
            Click(dialog.Next);
            StringAssert.Contains(dialog.Summary.Text, "定期実行");
            StringAssert.Contains(dialog.Summary.Text, "追加\n  • skill:guide");
            StringAssert.Contains(dialog.Summary.Text, "解除\n  • skill:docs-update");
            Assert.IsFalse(dialog.Summary.Text.Contains("priority:"));
            Click(dialog.Back);
            dialog.Skill.SelectedIndex = 0;
            Click(dialog.Next);
            StringAssert.Contains(dialog.Summary.Text, "追加\n  なし");
            StringAssert.Contains(dialog.Summary.Text, "解除\n  • skill:docs-update");
        }
        finally { dialog.Close(); }
        Assert.IsNull(dialog.Confirmed);
    }

    [TestMethod]
    [DataRow("複数指定")]
    [DataRow("無効な指定")]
    [DataRow("取得失敗")]
    public void WarningPreservesEveryExistingSkillWhenOnlyPriorityChanges(string warning)
    {
        var session = WithSkills with
        {
            Current = warning == "複数指定" ? [Docs, Guide] : [Invalid],
            Skills = warning == "取得失敗" ? [] : WithSkills.Skills,
            SkillError = warning == "取得失敗" ? warning : null
        };
        var dialog = new LabelDialog(session, false)
        {
            ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000
        };
        dialog.Loaded += (_, _) =>
        {
            try
            {
                StringAssert.Contains(dialog.SkillNote.Text, warning);
                Assert.AreEqual("現在の指定を維持", ((ComboBoxItem)dialog.Skill.SelectedItem).Content);
                dialog.Priority.SelectedIndex = 1;
                Click(dialog.Next);
                Click(dialog.Save);
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        };
        Assert.IsTrue(dialog.ShowDialog());
        CollectionAssert.AreEquivalent(session.Current.Select(l => l.Id).Append(4L).ToArray(),
            ((LabelChange.Issue)dialog.Confirmed!).Ids);
    }

    [TestMethod]
    public void TriageCanKeepButNotChangeOrClearSkills()
    {
        var session = WithSkills with { Permission = "triage" };
        var dialog = new LabelDialog(session, false);
        try
        {
            Assert.IsFalse(dialog.Skill.IsEnabled);
            StringAssert.Contains(dialog.SkillNote.Text, "write");
            Assert.IsNull(LabelChange.ForIssue(session, [1, 2], "priority:low", out _, Guide.Id));
            Assert.IsNull(LabelChange.ForIssue(session, [1, 2], "priority:low", out _, 0));
            Assert.IsNotNull(LabelChange.ForIssue(session, [1, 2], "priority:high", out _, Docs.Id));
        }
        finally { dialog.Close(); }
    }

    [TestMethod]
    public void ConfirmShowsTheActualChangesAndCancelNeverSaves()
    {
        var dialog = new LabelDialog(Session, false)
        {
            ShowInTaskbar = false, ShowActivated = false, Width = 430, Height = 410,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000
        };
        dialog.Show();
        try
        {
            dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            StringAssert.Contains(dialog.Target.Text, "demo/tasks  #42");
            var checkboxes = BoardTests.Descendants<CheckBox>(dialog.Choices).ToArray();
            Assert.AreEqual(4, checkboxes.Length);
            foreach (var checkbox in checkboxes)
                if (((LabelDialog.Choice)checkbox.DataContext).Label.Id != 1)
                    checkbox.IsChecked = checkbox.IsChecked != true;
            Click(dialog.Next);
            Assert.IsTrue(dialog.Save.IsVisible);
            StringAssert.Contains(dialog.Summary.Text, "追加\n  • 追加");
            StringAssert.Contains(dialog.Summary.Text, "PR の公開");
            StringAssert.Contains(dialog.Summary.Text, "回答後の自動再評価");
            StringAssert.Contains(dialog.Summary.Text, "前回の実行が失敗");
            Assert.IsFalse(dialog.Summary.Text.Contains("priority:"));
            Click(dialog.Back);
            dialog.Priority.SelectedIndex = 2;
            Click(dialog.Next);
            Assert.IsFalse(dialog.Save.IsVisible);
            StringAssert.Contains(dialog.Validation.Text, "priority:medium");
            dialog.Priority.SelectedIndex = 0;
            Click(dialog.Next);
            StringAssert.Contains(dialog.Summary.Text, "priority:low");
            StringAssert.Contains(dialog.Summary.Text, "priority:high");
            Assert.IsNull(dialog.Confirmed);
        }
        finally { dialog.Close(); }
        Assert.IsNull(dialog.Confirmed);
    }

    [TestMethod]
    public void PriorityKeepsUnrelatedChoicesAndReadyAdditionWarnsAboutSelection()
    {
        var session = Session with { Current = [Labels[0], Labels[2], Labels[3]] };
        var unchanged = LabelChange.ForIssue(session, [1, 2], null, out var error);
        Assert.IsNotNull(unchanged, error);
        CollectionAssert.AreEquivalent(new long[] { 1, 2, 3, 4 }, unchanged.Ids);
        StringAssert.Contains(unchanged.Summary, "通常の自動選定");
        var high = LabelChange.ForIssue(session, [1, 6], "priority:high", out error);
        Assert.IsNotNull(high, error);
        CollectionAssert.AreEquivalent(new long[] { 1, 4, 6 }, high.Ids);
        StringAssert.Contains(high.DescribeActual(session), "priority:low");
        StringAssert.Contains(high.Summary, "解除\n  • priority:low");
    }

    [TestMethod]
    public void TriageMayEditOrdinaryLabelsButCannotReleaseOrAuthorize()
    {
        var triage = Session with { Permission = "triage", Current = [Labels[4]] };
        Assert.IsNotNull(LabelChange.ForIssue(triage, [1, 5], "", out _));
        Assert.IsNull(LabelChange.ForIssue(triage, [1], "", out var error));
        StringAssert.Contains(error, "write");
        Assert.IsNull(LabelChange.ForIssue(triage, [2, 5], "", out _));
    }

    [TestMethod]
    public void SavingARepositoryChangeUsesOnlyReviewedValues()
    {
        var dialog = new LabelDialog(Session, true)
        {
            ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000
        };
        dialog.Loaded += (_, _) =>
        {
            try
            {
                dialog.LabelName.Text = "調査";
                dialog.Hex.Text = "#112233";
                Click(dialog.Next);
                dialog.LabelName.Text = "確認後の入力";
                Click(dialog.Save);
            }
            finally { if (dialog.IsVisible) dialog.Close(); }
        };
        Assert.IsTrue(dialog.ShowDialog());
        Assert.IsTrue(dialog.Confirmed is LabelChange.Repository { Id: null, Name: "調査", Color: "112233" });
    }

    [TestMethod]
    public void RepositoryManagementProtectsBothNamesButAllowsColorAndCreation()
    {
        Assert.IsNull(LabelChange.ForRepository(Guide, Docs.Name, "123abc", out _));
        foreach (var name in new[] { "ai-ready", "ai-needs-review", "priority:high", "priority:medium", "priority:low",
            "skill:docs-update", "Skill:test" })
        {
            Assert.IsNull(LabelChange.ForRepository(Labels[0], name, "123abc", out _));
            var original = Labels[0] with { Name = name };
            Assert.IsNull(LabelChange.ForRepository(original, name.ToUpperInvariant(), "123abc", out _));
            Assert.IsNull(LabelChange.ForRepository(original, "other", "123abc", out _));
            Assert.IsNotNull(LabelChange.ForRepository(original, name, "123abc", out _));
            Assert.IsNotNull(LabelChange.ForRepository(null, name, "123abc", out _));
        }
        var change = LabelChange.ForRepository(Labels[0], "新しい名前", "#123abc", out var error);
        Assert.IsNotNull(change, error);
        StringAssert.Contains(change.Summary, "リポジトリ全体");
        StringAssert.Contains(change.Summary, "bug");
        StringAssert.Contains(change.Summary, "新しい名前");
        Assert.AreEqual("123abc", change.Color);
    }
}
