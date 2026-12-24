using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Scheduler.Core.Contracts;

namespace Scheduler.GUI.Schedules;

public partial class ScheduleForm
{
    private DispatchForm? dispatch;
    private WorkflowTarget? inputTarget;
    private bool updatingJson;

    private void ClearFields()
    {
        inputTarget = null;
        dispatch = null;
        InputFields.Children.Clear();
        ScheduleWarning.Visibility = Visibility.Collapsed;
        InputStatus.Text = Inputs.Text.Trim() == "{}" ? "選択した Workflow と Ref の Inputs を取得します。" :
            "入力済みの JSON を保持しています。選択した対象の入力項目を確認してください。";
        JsonPanel.IsExpanded = true;
    }

    private void ShowFields(WorkflowTarget target, DispatchForm form, Dictionary<string, JsonElement> values)
    {
        ClearFields();
        dispatch = form;
        inputTarget = target;
        if (form.Scheduled)
        {
            ScheduleWarning.Text = "GitHub 側にも定期実行の設定があります。有効化する前に二重起動がないか確認してください。";
            ScheduleWarning.Visibility = Visibility.Visible;
        }
        if (!form.CanDispatch)
        {
            InputStatus.Text = "この Workflow は既定ブランチまたは指定した Ref で手動実行に対応していません。";
            return;
        }
        InputStatus.Text = form.Inputs.Count == 0 ? "入力項目はありません。" :
            "未指定の項目は Workflow 側の既定値を使用します。";
        JsonPanel.IsExpanded = values.Count > 0;
        foreach (var field in form.Inputs)
        {
            var required = field.Required && !field.HasDefault;
            var label = $"{field.Name}（{field.Type}・{(required ? "必須" : "省略可")}）";
            InputFields.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
            string? current = values.TryGetValue(field.Name, out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
                : null;

            void Update(string? text)
            {
                if (text == null)
                    values.Remove(field.Name);
                else if (field.Type == "boolean" && bool.TryParse(text, out var flag))
                    values[field.Name] = JsonSerializer.SerializeToElement(flag);
                else if (field.Type == "number" && TryNumber(text, out var number))
                    values[field.Name] = number;
                else
                    values[field.Name] = JsonSerializer.SerializeToElement(text);

                updatingJson = true;
                try { Inputs.Text = JsonSerializer.Serialize(values, SchedulerJson.Options); }
                finally { updatingJson = false; }
            }

            Control editor;
            if (field.Type is "choice" or "boolean" or "environment")
            {
                var list = new ComboBox();
                list.Items.Add("未指定");
                foreach (var option in field.Options) list.Items.Add(option);
                list.SelectedIndex = current == null ? 0 :
                    Enumerable.Range(1, field.Options.Count).FirstOrDefault(i => field.Options[i - 1] == current);
                list.SelectionChanged += (_, _) => Update(list.SelectedIndex > 0 ? field.Options[list.SelectedIndex - 1] : null);
                editor = list;
            }
            else
            {
                var text = new TextBox { Text = current ?? "" };
                text.TextChanged += (_, _) => Update(text.Text.Length == 0 ? null : text.Text);
                editor = text;
            }
            AutomationProperties.SetName(editor, label);
            InputFields.Children.Add(editor);
        }
    }

    private static bool TryNumber(string text, out JsonElement number)
    {
        try
        {
            number = JsonElement.Parse(text);
            return number.ValueKind == JsonValueKind.Number;
        }
        catch (JsonException)
        {
            number = default;
            return false;
        }
    }

    private void CheckInputs(WorkflowTarget target, Dictionary<string, JsonElement> values)
    {
        if (lookup != null) throw new FormatException("GitHub からの取得が完了してから保存してください。");
        if (dispatch == null || target != inputTarget) return;
        if (!dispatch.CanDispatch)
            throw new FormatException("手動実行に対応する Workflow と Ref を選択してください。");
        if (values.Keys.Any(k => !dispatch.Inputs.Any(f => f.Name == k)))
            throw new FormatException("定義にない Inputs があります。JSON を確認してください。");
        foreach (var field in dispatch.Inputs)
        {
            if (!values.TryGetValue(field.Name, out var value))
            {
                if (field.Required && !field.HasDefault)
                    throw new FormatException($"必須項目「{field.Name}」を入力してください。");
                continue;
            }
            bool valid = field.Type switch
            {
                "number" => value.ValueKind == JsonValueKind.Number,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "choice" or "environment" => value.ValueKind == JsonValueKind.String &&
                    field.Options.Contains(value.GetString()),
                _ => value.ValueKind == JsonValueKind.String
            };
            if (!valid) throw new FormatException($"「{field.Name}」の値を確認してください。");
        }
    }
}
