# 指定実行の送信と照合

[共通契約](../../../docs/plans/kanban-contract.md) の送信部分を実装するライブラリ。[Issue ボード](../Kanban.GUI/README.md)の指定依頼と復旧に使用します。

## 呼び出し側の確認

- 認証済みの `gh` の絶対パス、`github.com` の単一の `owner/name`、現在の既定ブランチ名を `TargetedDispatcher` に渡す。クリック時も認証利用者、権限、既定ブランチ、対象の実行可否を再確認し、変わっていたら送らない。引数を Issue の本文や起動名から決めない。
- 明示操作時だけ `RequestAsync(issueNumber)` を呼ぶ。`GitHubCliClient.DispatchAsync` に渡す無効の `ScheduleDefinition` は一時的な入力で、Scheduler に登録しない。送信は `codex-issues.yml` の ref と指定用の文字列3項目のみ。予約は端末内の同じ利用者・保存先で共有する。別の端末との競合はワーカーが最終判断する。
- 既定の保存先は `%LOCALAPPDATA%\Kanban.Dispatch`。定期実行の枠や判定日に依存する予約・履歴と分離し、ファイル排他のもとで `requests.json` を同じディレクトリの一時ファイルから置換する。予約、照合した試行、解決時刻だけを保持し、入力の自由記述や CLI の生出力は保存しない。初期化済みの履歴が欠落・破損したら送らず、保存先を保全して確認する。他の保存先へ切り替えて再送しない。
- 再起動時は `RecoverAsync()`、更新時は `ReconcileAsync(requestId)` で GET のみ行う。`HistoryAsync()` は保存済みの全履歴を対象リポジトリに絞って返す。保存先を読めない場合は例外を表示用の固定文言に置き換え、送信を止める。照合には既存の `WorkflowRun` が保持しない起動名・試行番号が必要なため、同じ `gh` から追加取得する。
- `Unknown` は再送しない。`Actions` のリンクから `RunTitle`、対象、試行、Issue の開始・結果コメントを照合する。複数一致や取得不足なら一意に推定しない。`Accepted` や Run 成功は実装成功を意味しない。取消・再実行は元の試行の記録と分けて確認する。
- 利用者が実行終了または未受理、Issue・PR・ブランチと変更の保全を確認した後のみ、同じ依頼 ID と表示時の `LastCheckedUtc` で `ConfirmReviewedAsync` を呼ぶ。確認の記録自体は送信しない。実行中の試行や未照合の受付を解決扱いにしない。

## 模擬試験

リポジトリ直下で `dotnet test GitHubActionsScheduler/tests/Kanban.Dispatch.Tests/Kanban.Dispatch.Tests.csproj` を実行する。共有例と一時保存先を使い、実際の GitHub への依頼は送らない。
