using System.Windows;
using System.Windows.Controls;
using Kanban.Read;

namespace Kanban.GUI;

public partial class LabelDialog : Window
{
    internal sealed class Choice(BoardLabel label, bool selected)
    {
        public BoardLabel Label => label;
        public bool Selected { get; set; } = selected;
    }

    private readonly LabelSession session;
    private readonly bool manage;
    private LabelChange? pending;
    internal LabelChange? Confirmed { get; private set; }

    internal LabelDialog(LabelSession session, bool manage)
    {
        InitializeComponent();
        this.session = session;
        this.manage = manage;
        Target.Text = manage ? session.Repository : $"{session.Repository}  #{session.Number}";
        ShowInputs();
        if (!session.CanWrite && (manage || session.Permission != "triage"))
        {
            Validation.Text = "この操作の権限を確認できないため、閲覧のみ可能です。";
            Next.IsEnabled = IssuePanel.IsEnabled = RepositoryPanel.IsEnabled = false;
        }
        var catalog = session.Catalog.OrderBy(l => l.Name);
        if (manage)
        {
            Original.ItemsSource = catalog.Prepend(new BoardLabel(0, "＋ 新規作成", "036B63"));
            Original.SelectedIndex = 0;
            return;
        }

        var selected = session.Current.Select(l => l.Id).ToHashSet();
        Choices.ItemsSource = catalog.Where(l => !l.IsSkill && !LabelChange.Priorities.Contains(l.Name))
            .Select(l => new Choice(l, selected.Contains(l.Id))).ToArray();
        var priorities = session.Current.Select(l => l.Name).Intersect(LabelChange.Priorities).ToArray();
        if (priorities.Length > 1)
        {
            Priority.Items.Add(new ComboBoxItem { Content = "現在の組み合わせを維持（最高を適用）" });
            Priority.SelectedIndex = Priority.Items.Count - 1;
        }
        else Priority.SelectedIndex = Array.IndexOf(LabelChange.Priorities, priorities.SingleOrDefault()) + 1;
        PriorityNote.Text = priorities.Length == 0 ? "現在の優先度ラベルなし" : "現在  " + string.Join("、", priorities);
        ShowSkills();
        Hold.Text = session.HoldReason == null ? "" :
            $"保留理由　{session.HoldReason}\n回答後の自動再評価では ai-ready と ai-needs-review を残してください。";
    }

    private void ShowSkills()
    {
        var current = session.Current.Where(l => l.IsSkill).ToArray();
        var notes = new List<string>();
        Skill.Items.Add(new ComboBoxItem { Content = "指定なし", Tag = 0L });
        Skill.SelectedIndex = 0;
        foreach (var label in session.Skills.OrderBy(l => l.Name, StringComparer.Ordinal))
        {
            var name = label.Name[6..];
            var item = new ComboBoxItem { Content = name, Tag = label.Id, ToolTip = name };
            Skill.Items.Add(item);
            if (current.Length == 1 && current[0] == label) Skill.SelectedItem = item;
        }
        if (session.SkillError != null) notes.Add(session.SkillError);
        else if (session.Skills.Count == 0) notes.Add("許可設定・定義・ラベルが揃ったスキルはありません。");
        if (current.Length > 0 && Skill.SelectedIndex == 0)
        {
            var reason = current.Length > 1 ? "複数指定" : session.SkillError == null ? "無効な指定" : "未確認";
            notes.Add($"スキルは{reason}です。現在のラベル　{string.Join("、", current.Select(l => l.Name))}");
            Skill.SelectedIndex = Skill.Items.Add(new ComboBoxItem { Content = "現在の指定を維持" });
        }
        if (!session.CanWrite) notes.Add("スキルの変更には write・maintain・admin のいずれかが必要です。");
        Skill.IsEnabled = session.CanWrite && Skill.Items.Count > 1;
        SkillNote.Text = string.Join("\n", notes);
    }

    private void OriginalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Original.SelectedItem is not BoardLabel label) return;
        LabelName.Text = label.Id == 0 ? "" : label.Name;
        Hex.Text = label.Color;
        Validation.Text = "";
    }

    private void Review(object sender, RoutedEventArgs e)
    {
        var original = Original.SelectedItem as BoardLabel;
        pending = manage
            ? LabelChange.ForRepository(original?.Id == 0 ? null : original, LabelName.Text, Hex.Text, out var error)
            : LabelChange.ForIssue(session, Choices.Items.Cast<Choice>().Where(c => c.Selected).Select(c => c.Label.Id),
                (string?)((ComboBoxItem)Priority.SelectedItem).Tag, out error,
                (long?)(Skill.SelectedItem as ComboBoxItem)?.Tag);
        Validation.Text = error;
        if (pending == null) return;
        Title = "保存内容を確認";
        Summary.Text = pending.Summary;
        IssuePanel.Visibility = RepositoryPanel.Visibility = Next.Visibility = Visibility.Collapsed;
        Summary.Visibility = Back.Visibility = Save.Visibility = Visibility.Visible;
        Scroll.ScrollToTop();
        Back.Focus();
    }

    private void ReturnToEdit(object sender, RoutedEventArgs e) => ShowInputs();

    private void ShowInputs()
    {
        pending = null;
        Title = manage ? "リポジトリのラベル管理" : "ラベルを編集";
        IssuePanel.Visibility = manage ? Visibility.Collapsed : Visibility.Visible;
        RepositoryPanel.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
        Summary.Visibility = Back.Visibility = Save.Visibility = Visibility.Collapsed;
        Next.Visibility = Visibility.Visible;
        Scroll.ScrollToTop();
    }

    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (pending == null) return;
        Confirmed = pending;
        DialogResult = true;
    }

    internal static void ShowFailure(Window owner, LabelSession session, LabelChange change, string message, string actual)
    {
        var dialog = new LabelDialog(session, change is LabelChange.Repository)
        {
            Owner = owner, Title = "変更結果を照合"
        };
        dialog.IssuePanel.Visibility = dialog.RepositoryPanel.Visibility = dialog.Next.Visibility = Visibility.Collapsed;
        dialog.Cancel.Content = "閉じる";
        dialog.Summary.Visibility = Visibility.Visible;
        dialog.Summary.Text = $"{message}\n\n【確認した変更】\n{change.Summary}\n\n【GitHub の再取得結果】\n{actual}";
        dialog.ShowDialog();
    }
}
