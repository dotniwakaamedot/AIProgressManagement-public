# Windows タスク管理の確認

## 接続と制約

Windows 11 で `new WindowsTaskManager(executablePath, workingDirectory)` を作成し、`RegisterAsync(manager.Definition, token)` を呼び出します。実行ファイルと作業ディレクトリには、信頼できる既存の絶対パスを渡してください。環境変数の展開を避けるため `%` を含むパスは使用できません。タスク名は `WindowsTaskManager.TaskName`（ルートの `GitHubActionsScheduler.Dispatcher`）です。

- 実行ユーザーは管理操作を行う Windows アカウントです。既存の対話セッションを使い、通常権限で実行します。資格情報の入力・保存はしません。ログオフ中や再起動後のログオン前は動作しません。画面ロック時や EMU の認証可否は #46 で確認します。
- 次の UTC 分から毎分、無期限に引数なしで起動します。重複起動を無視し、バッテリー動作中も判定を継続します。復帰直後の起動は保証されません。Windows の最終結果は Dispatcher プロセスの結果で、GitHub の受理・完了とは別です。
- 同じ登録の再要求では既存の有効・無効を維持します。実行先の移動時は旧パスで解除してから新しいパスで登録します。外部から同時に登録内容を変更しないでください。Windows の解除 API は名前指定で、照合と解除は一体の操作ではありません。
- `Missing` は未登録、`AccessDenied` は Windows の権限不足、`Conflict` は管理対象外の名前・定義、実行ユーザーの違い、または登録競合です。別ユーザーでの再登録や上書きをせず、Windows のタスク スケジューラで対象を確認します。`InvalidPath` のときは実行先を確認します。登録済みの実行先が消えても、同じ所有者・定義なら無効化・解除できます。`Failed` など結果が不明な場合は変更を繰り返さず照会してください。

[Microsoft の登録 API](https://learn.microsoft.com/en-us/windows/win32/taskschd/taskfolder-registertask) と [StartWhenAvailable](https://learn.microsoft.com/en-us/windows/win32/taskschd/tasksettings-startwhenavailable) を参照してください。

## 通常試験と読み取り専用確認

`GitHubActionsScheduler` で実行します。通常試験は模擬タスクのみを使います。読み取り専用確認は Windows のタスク スケジューラに接続し、無作為な名前の未登録確認と、メモリ内での定義の往復を行います。どちらも登録しません。

```powershell
dotnet test tests/Scheduler.Core.Tests -c Release --filter 'FullyQualifiedName~WindowsTaskManagerTests'
dotnet test tests/Scheduler.Core.Tests -c Release -p:DefineConstants=WINDOWS_TASK_PROBE --filter 'FullyQualifiedName=Scheduler.Core.Tests.WindowsTasks.WindowsTaskProbe.ReadOnly' --nologo
```

## 実機での登録試験（承認済みの隔離環境のみ）

1. Windows 11 の隔離アカウントでログオンし、通常権限の PowerShell を使います。本番の実行ファイル、GitHub、認証情報は使いません。上記の読み取り専用確認を先に実施してください。
2. 次の試験は毎回新しい `Scheduler.Probe.<GUID>` をルートに作成し、Windows の `System32\hostname.exe` を引数なしで実行します。コンソールに表示された検証タスク名を控えます。実行中にテストプロセスを停止しないでください。

```powershell
$env:SCHEDULER_PROBE_ID = [Guid]::NewGuid().ToString('N')
Write-Output "Scheduler.Probe.$env:SCHEDULER_PROBE_ID"
$env:SCHEDULER_ALLOW_TASK_PROBE = '1'
try {
    dotnet test tests/Scheduler.Core.Tests -c Release -p:DefineConstants=WINDOWS_TASK_PROBE --filter 'FullyQualifiedName=Scheduler.Core.Tests.WindowsTasks.WindowsTaskProbe.RegisterIsolatedTask' --logger 'console;verbosity=detailed'
} finally {
    Remove-Item Env:SCHEDULER_ALLOW_TASK_PROBE
    Remove-Item Env:SCHEDULER_PROBE_ID
}
```

3. 未登録、登録、有効→無効→有効、3分以内に最終結果 0 と最終・次回時刻、解除後の未登録を順番に確認します。1件合格と該当名の消失を確認してから、日時、Windows の版、対象コミット、結果、制約を記録します。未実施・権限不足・時間切れは合格に含めません。
4. 途中停止・登録直後の照会失敗時は検証用のタスクが残り得ます。Windows のタスク スケジューラで、今回の完全な名前・登録日時・実行ユーザー・操作（引数なしの `hostname.exe`）が一致する1件だけを確認して無効化・削除し、消失を確認します。一致しない場合は変更せず管理者に確認してください。
