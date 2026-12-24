# 監視と操作の接続方法

[共通シェル](../MainWindow.xaml.cs) は [GuiServices](../Operations/GuiServices.cs) の `Monitor` から監視画面を構築する。画面を表示すると環境とスケジュール、Windows タスクの状態を読み込む。「再読み込み」または `ReloadAsync()` で編集後の一覧も更新する。診断と予約照合はボタンを押した場合だけ実施する。

[MonitorServices](../Operations/MonitorServices.cs) には次の実装を渡す。

- `LoadSnapshot` はユーザー別の保存先と Dispatcher の開始・正常終了、スケジュールの表示項目だけを返す。秘密情報、CLI の出力、Inputs を表示データに含めない。
- `Diagnose` はタスク ID に対応する接続診断と任意の Runner 照会の結果を別々に返す。起動権限が不明な場合は `Unknown` のままにする。
- `Dispatcher` は定期実行と同じ判定を通す。手動ボタンでは確認を1回ずつ消費し、要求ごとに個別の ID を渡す。
- `Tasks` と `TaskDefinition` には管理対象の実装と登録定義を指定する。変更後に状態を再照会する。
- `History` は判定日の UTC 日付を指定して読み込む。画面には受理結果、Run の状態、最終結果、保留の解決を別々に表示する。
- `Reservations` は予約時の対象と時刻に合う候補だけを返し、解決時にも排他下で対象と状態を再検証する。画面では期限超過かつ完全な照合結果で Run ID 未確定のものに限り、候補と根拠を明示して紐付けできる。未受理確認には監査記録の確認が必要。確認できないときは保留を維持する。既知の Run ID がある場合は Dispatcher による追跡に任せる。

Windows で `GitHubActionsScheduler` から `dotnet test tests/Scheduler.Monitor.Tests -c Release` を実行する。共通ソリューションから独立した STA テストで、WPF のコントロールに模擬サービスを接続する。実際の GitHub 通信、Windows タスクの変更は行わない。
