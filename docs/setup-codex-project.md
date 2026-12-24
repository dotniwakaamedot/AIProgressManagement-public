# Windows から既存プロジェクトに Codex ワーカーを導入する

[Setup-CodexProject.ps1](../scripts/Setup-CodexProject.ps1) は、ローカルの Git リポジトリを指定して GitHub.com の非公開リポジトリを準備する。導入対象のアプリやカンバンを起動せず、Issue の作成、ラベル変更、実装依頼、マージも行わない。既存のワークフローを更新する場合は[手動導入と共有方式](reuse-codex-workflow.md)を参照。

## 1. 診断

Windows x64 の通常ユーザーで Windows PowerShell 5.1 を開く。Git for Windows、Git Bash、GitHub CLI と、Codex CLI が未導入なら Node.js と npm を用意する。対象の `origin` は GitHub.com の HTTPS または SSH URL を使う。初回コミットを既定ブランチに反映し、Issues と Actions を有効にする。GitHub CLI には対象の管理権限と、ワークフロー・ブランチ・PR を作成できる認証が必要。認証されていない場合は `gh auth login --hostname github.com --web` でログインする。

```powershell
# 公開版のルートで実行。次のパスと所有者・リポジトリ名は導入先に合わせる。
$setup = '.\scripts\Setup-CodexProject.ps1'
$target = 'C:\Work\example-project'
$repo = 'example-owner/example-project'
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File $setup -TargetPath $target
```

別のプロジェクトでは `$target` と `$repo` を変更する。以降は同じ PowerShell で一段階ずつ進める。既定の `Plan` は読み取りのみ。表示された所有者、対象、既定ブランチ、Actions の権限、Runner を照合する。`Missing` は新規導入、`Installed` は3件の内容が一致、`Conflict` は一部のみ配置済み、または内容・形式が異なる状態。変更する段階では `-Repository` と `origin` の一致が必要。各コマンドの末尾に `-WhatIf` を付けると変更前で止まる。

## 2. 導入用のドラフト PR を作る

対象の3ファイルに未コミットの変更がある場合や、GitHub にないファイルが手元にある場合は停止する。既存の作業を保全し、同じ目的の PR があればそちらを優先する。従来の配置スクリプトで生成した入口には通常選定の上限指定がない。今回の設定に合わせる場合は `jobs.worker.with` に `max_issues: 1` を追加し、既存の3ファイルをレビュー対象とする。

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File $setup -TargetPath $target -Repository $repo -Stage Propose
```

GitHub の既定ブランチを基に `setup/codex-issue-worker` を作成する。対象のローカルファイルやインデックスは変更しない。導入元のチェックアウトから2つの処理定義と手動起動用の入口を生成する。信頼できる版を使用すること。既存の push・PR 用 CI はブランチ作成や PR 作成で動く場合がある。

別の担当者が PR の3ファイル、起動条件、ジョブごとの権限、テスト結果を確認し、承認後に既定ブランチへマージする。入口は `workflow_dispatch` のみで通常選定は最大1件。番号指定には `mode`、`issue_number`、`request_id` を使う。マージ後、同じ導入元で `Plan` を再実行し `Installed` を確認する。

## 3〜5. 権限、Runner、Codex 認証を準備する

**事前にリポジトリ全体のワークフローと利用者を確認する。** [PR 作成・承認の許可](https://docs.github.com/en/rest/actions/permissions#set-default-workflow-permissions-for-a-repository)はリポジトリ全体に適用される。永続 Runner は同じラベル条件に合う他のジョブも実行できる。信頼できる非公開プロジェクトに限り、不要な認証情報を持たない専用の Windows アカウントで使う。[Runner の運用上の制約](../README.md#windows-self-hosted-runner)も確認する。

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File $setup -TargetPath $target -Repository $repo -Stage Configure
```

1. 変更前に3ファイルと起動設定を確認する。Runner と同じアカウントの `%LOCALAPPDATA%\codex-issue-worker` で ChatGPT ログインを確認する。CLI がない場合は npm でワークフローと同じ版をグローバルに導入する。未ログイン時はブラウザーで本人がログインする。ブラウザーが開かない場合は中断し、[専用ホームでのログイン](../README.md#codex-のログイン)を完了してから再開する。認証コードやトークンを貼り付けたり記録したりしない。
2. 必要な場合だけ Actions に PR 作成・承認を許可し、既定のトークン権限が変わっていないことを読み戻す。Actions の利用制限は緩和しない。
3. [公式リリース](https://github.com/actions/runner/releases)の Windows x64 配布物の SHA-256 を照合してから、`%LOCALAPPDATA%\AIProgressManagement\Runners\codex-<リポジトリID>` に展開する。登録用の一時トークンは登録プロセスに渡す。登録後にローカルと GitHub の ID、名前、対象、ラベルを確認する。既存の同名 Runner を置き換えない。サービスや自動起動タスクは作成しない。

## Runner を起動する

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File $setup -TargetPath $target -Repository $repo -Stage Start
```

登録と認証、未完了の実行、既存プロセスを確認し、現在の端末で `run.cmd` を起動する。起動後は新たに届くジョブを実行できる。GitHub の **Settings → Actions → Runners** で `Idle` と `self-hosted`、`Windows`、`X64`、`codex-issue` を確認する。終了はジョブ完了後に Ctrl+C。PowerShell の実行ポリシーは組織の設定に従い、起動前に[初回準備](../GitHubActionsScheduler/src/Kanban.GUI/README.md#初回の準備)を確認する。

ここまでで導入は終了。カンバンの接続と Issue の実行は[別の手順](../GitHubActionsScheduler/src/Kanban.GUI/README.md#github-に接続する)で行う。

## 中断・復旧

- 失敗や通信断の後は `Plan` と GitHub の実際の状態を照合する。認証エラーでは、GitHub CLI の認証先、ワークフロー書き込みとリポジトリ管理の権限を確認する。
- 同じブランチの PR があれば内容と状態を確認する。ブランチだけなら既定ブランチとの差分と未反映の PR がないことを確認し、必要に応じて既存ブランチから PR を作る。自動で上書き・再送しない。
- `Configure` は完了済みの設定を再利用する。途中で失敗しても適用済みの権限は残る。導入を取りやめる場合は元の設定と他の利用者への影響を確認し、今回変更した設定だけを **Settings → Actions → General** で戻す。
- 登録結果が不明なら再登録せず、GitHub の Runner と専用フォルダの `.runner` の所有者・リポジトリ・ID・名前を照合する。不完全な展開は未登録かつ停止中と確認してから退避する。撤去時はジョブ終了と停止を確認し、[GitHub の削除手順](https://docs.github.com/en/actions/how-tos/manage-runners/self-hosted-runners/remove-runners)で今回の登録だけを解除して不在を確認する。ワークフローの撤去は差分をレビューして PR で行う。
- 既存の別 Runner や待機中のジョブがある場合は、対象と影響を確認してから手動で運用を調整する。意図が分からないジョブをキャンセルしない。
