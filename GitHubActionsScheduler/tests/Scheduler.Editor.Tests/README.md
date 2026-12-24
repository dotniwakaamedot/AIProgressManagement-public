# スケジュール設定画面の確認

Windows 11 と .NET 10 SDK を使い、リポジトリ直下で次のコマンドを実行します。画面試験は共有の `Scheduler.sln` には含まれていません。

```powershell
dotnet test GitHubActionsScheduler/tests/Scheduler.Editor.Tests -c Release
```

`EditorTests.cs` は STA スレッドで WPF の一覧とフォームをレイアウトし、入力やボタン操作を試験します。`examples/v1` の架空データとメモリ上の保存先を使用します。通常起動のシェルと実サービスの接続、GitHub の権限、実ファイルへの保存、予定の再計算はここでは検証しません。

## #59 での接続方法

1. `MainWindow` は `StoreEditorSource.LoadLocalAsync` で読み込んだ `EditorData` を使い、`new ScheduleEditor(source, data)` を表示します。初期化後は空の設定です。「再読込」で `IEditorSource.LoadAsync` を呼び、枠の内訳が未取得のリポジトリは `Usage` に含めません。取得した場合は待機除外時も待機ジョブの実数を渡します。
2. `IEditorSource.SaveAsync` が受け取る `SettingsEdit` は表示開始時の世代・版と変更後の設定です。排他中に読み直した状態との競合は `OperationStatus.Conflict`、排他を取れない場合は `Busy` を返します。競合しても画面は入力を保持し、再読込を促します。
3. 保存時は最新状態の予約等を維持し、設定と予定を対応づけます。新規・変更時に `IScheduleCalculator.ApplyEdit` を使用し、世代・版を `SaveSettingsAsync` に渡します。成功時は `OperationStatus.Completed` と保存後の `EditorData` を返します。

初回日時と日次は現地時刻で分単位に指定し、初回日時は UTC に変換して保存します。Inputs は JSON オブジェクトで、値は文字列・数値・真偽値を使います。画面では既知のトークン形式などの一部を拒否しますが、すべての秘密情報を検出できるわけではありません。秘密情報は入力しないでください。
