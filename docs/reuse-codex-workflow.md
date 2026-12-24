# 別リポジトリで Codex の Issue ワークフローを使う

非公開の導入先で Issue に `ai-ready` を付け、ワークフローを手動で起動すると、Codex が実装を試み、変更があれば導入先にドラフト PR を作成します。基本の導入方法はワークフローのコピーです。共有方式を使う場合は、例の `example-owner/worker-templates` を管理下の非公開の共有元に置き換え、利用する版を確認してください。

## ワークフロー本体をコピーする

このリポジトリのルートから、PowerShell で次を実行します。`-TargetPath` には、導入先のローカル Git リポジトリのルートを指定します。

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\scripts\Install-CodexIssueWorkflow.ps1 -TargetPath 'D:\Projects\TargetRepository' -WhatIf
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\scripts\Install-CodexIssueWorkflow.ps1 -TargetPath 'D:\Projects\TargetRepository'
```

`-WhatIf` で配置予定を確認できます。`RemoteSigned` の指定は起動した PowerShell プロセスにだけ適用されます。ツールは導入先の `.github/workflows/` にワークフロー本体と手動実行用の起動設定を配置します。同じ内容のファイルはそのまま使い、内容の異なるファイルがあれば配置を中止します。反映するには、導入先で差分を確認し、3 ファイルをコミットして既定ブランチに取り込んでください。

導入先で必要な GitHub Actions の権限、Runner、認証、ラベルは[呼び出し元の設定](#呼び出し元を設定する)で確認できます。設定後は[初回の実行手順](#初回の実行を確認する)に進んでください。定期実行が必要な場合は、起動用 YAML に[スケジュール](#runner-ラベルと定期実行を設定する)を追加してください。

手動で配置する場合は、[順次実行の定義](../.github/workflows/reusable-codex-issues.yml)と[1件分の処理](../.github/workflows/process-codex-issue.yml)をコピーします。[呼び出し側の YAML 例](#呼び出し側の-yaml-を配置する)の `uses` を `./.github/workflows/reusable-codex-issues.yml` に変更し、3 ファイルを同じブランチに置きます。旧版のコピーを更新する場合も、2 つの再利用ワークフローを同じ版でそろえてください。

## 共有元を設定する

1. GitHub 上で、利用する共有元のブランチまたはコミットの `.github/workflows/` に `reusable-codex-issues.yml` と `process-codex-issue.yml` があることを確認します。以下の YAML は、共有元の `main` に本体が配置されていることを前提にしています。
2. 共有元の **Settings → Actions → General → Access** で、同じ所有者の非公開リポジトリからのアクセスを許可します。公開範囲や所有者の条件で共有できない場合は、[ワークフロー本体をコピーする](#ワークフロー本体をコピーする)手順を使います。 [GitHub の非公開リポジトリの共有設定](https://docs.github.com/en/actions/how-tos/reuse-automations/share-across-private-repositories)

## 呼び出し元を設定する

1. Issues を有効にして、`ai-ready` ラベルを作成します。`ai-needs-review` はワークフローが必要に応じて作成します。
2. **Settings → Actions → General** で Actions を有効にし、**Workflow permissions** の **Allow GitHub Actions to create and approve pull requests** を有効にします。利用できる Actions を制限している場合は、再利用ワークフローと、その中で使用する `actions/checkout`、`actions/setup-node`、`actions/upload-artifact`、`actions/download-artifact` を許可対象に含めます。 [GitHub Actions のリポジトリ設定](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/enabling-features-for-your-repository/managing-github-actions-settings-for-a-repository)
3. 呼び出し元の **Settings → Actions → Runners** で、利用できる Windows x64 Self-hosted Runner が `Idle` と表示されることを確認します。必要なラベルは `self-hosted`、`Windows`、`X64` と、既定のカスタムラベル `codex-issue` です。共有元にだけ登録されたリポジトリ専用 Runner を使っている場合は、呼び出し元にも利用可能な Runner を用意します。組織 Runner を使う場合は、呼び出し元にその Runner の利用を許可します。 [再利用ワークフローでの Runner の扱い](https://docs.github.com/en/actions/reference/workflows-and-actions/reusing-workflow-configurations#how-reusable-workflows-use-runners)
4. Runner の実行アカウントで Git、Git Bash、GitHub CLI を使えるようにし、Codex CLI の専用ホームに ChatGPT でログインします。GitHub 操作には呼び出し元の `GITHUB_TOKEN` が使われます。 [Runner の要件](../README.md#windows-self-hosted-runner) · [Codex のログイン手順](../README.md#codex-のログイン)

## 呼び出し側の YAML を配置する

呼び出し元の既定ブランチに `.github/workflows/codex-issues.yml` を追加します。この例では手動で起動します。利用する版を固定する場合は、`@main` の `main` を、共有元の GitHub 上で本体が存在するコミットの完全な SHA に置き換えます。 [再利用ワークフローの参照方法](https://docs.github.com/en/actions/how-tos/reuse-automations/reuse-workflows#calling-a-reusable-workflow)

```yaml
name: Codex issue worker
run-name: ${{ inputs.mode == 'targeted' && format('codex-targeted {0} {1}', inputs.issue_number, inputs.request_id) || 'Codex issue worker' }}

on:
  workflow_dispatch:
    inputs:
      mode:
        description: auto or targeted
        type: string
        default: auto
      issue_number:
        description: Issue number (targeted only)
        type: string
      request_id:
        description: New lowercase UUID v4 (targeted only)
        type: string

permissions: {}

jobs:
  worker:
    uses: example-owner/worker-templates/.github/workflows/reusable-codex-issues.yml@main
    permissions:
      actions: read
      contents: write
      issues: write
      pull-requests: write
    with:
      mode: ${{ github.event_name == 'schedule' && 'auto' || inputs.mode }}
      issue_number: ${{ inputs.issue_number }}
      request_id: ${{ inputs.request_id }}
```

新しい入口は[指定実行と通常起動](../README.md#指定実行)の両方に対応します。上記のファイル名、起動名、入力3項目とその伝達をセットで使用してください。古い入口で新しい本体を呼ぶと、入力省略時は通常起動になります。古い本体には新入力を渡せません。指定実行では GitHub.com の呼び出し元の既定ブランチ、実行者と起動名を照合します。定期実行を追加する場合も指定入力は空のままにし、二つの定期起動を有効にしないでください。

`actions: read` は保留・公開前や公開応答が不明な場合の実行状態の照合、`contents: write` は作業ブランチの作成、`issues: write` はラベルとコメントの更新、`pull-requests: write` はドラフト PR の作成に使います。再利用ワークフローはジョブごとに権限を絞り、保留時に Actions・Contents・Pull requests を読み取り、Codex の実装ジョブには読み取り権限を割り当てます。

**既存の導入先も呼び出し側に `actions: read` を追加してください。** コピー方式では 3 ファイルを一緒に更新します。公開応答を受信できなかった場合は、[実行と公開結果の照合手順](../README.md#再実行と復旧)を確認してください。

コメントでの回答を既存の導入先にも反映する場合、SHA 固定の呼び出し元では `uses` を変更が入ったレビュー済みコミットの完全な SHA に更新します。コピー方式では本体の差分を確認して取り込みます。導入先に反映後、[回答できる投稿者と保留解除の手順](../README.md#動作と運用)を確認し、更新したブランチから新しい実行を開始してください。過去の実行の再試行では古いコードが使われる場合があります。

## 初回の実行を確認する

1. 呼び出し元で、処理対象となる Issue がない状態にします。**Actions → Codex issue worker → Run workflow** で呼び出し元の既定ブランチを選び、起動します。`select` が成功し、後続ジョブがスキップされれば、ワークフローの呼び出し、Runner への割り当て、Issue 一覧の取得を確認できています。 [GitHub の手動実行の仕様](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_dispatch)
2. 呼び出し元に検証用 Issue を1件作り、`ai-ready` を付けて、もう一度手動実行します。既定では最大 3 件を順次処理するため、初回は検証用 Issue だけが選ばれる状態にします。 [Issue の選定条件](../README.md#動作と運用)

   検証用 Issue には次の本文を使えます。例のファイルがすでにある場合は、未使用のファイル名に置き換えます。

   ```markdown
   ## 目的

   Codex ワークフローがこのリポジトリにドラフト PR を作成できることを確認する。

   ## 受け入れ条件

   - リポジトリ直下に `codex-worker-smoke-test.md` を作成する。
   - ファイルの内容は見出し `# Codex Worker Smoke Test` の1行とし、末尾に改行を入れる。
   - 差分はこのファイル1件とする。
   ```

3. `select` のログで選ばれた Issue 番号を確認します。`publish` と `record` が成功したら、呼び出し元のドラフト PR に指定ファイルがあり、本文に `Closes #番号` が入っていることを確認します。Issue の結果コメントには PR と Actions のリンクがあり、`ai-needs-review` が外れていることを確認します。

## Runner ラベルと定期実行を設定する

| 設定項目 | 設定方法 |
| --- | --- |
| 1 回の上限 | `jobs.worker.with.max_issues` に 1〜3 の整数を指定します。既定は 3 です。保留・失敗も件数に含みます。[継続と停止の条件](../README.md#動作と運用)を確認してください。 |
| Runner のカスタムラベル | `jobs.worker.with.runner_label` に指定します。省略時は `codex-issue` です。`self-hosted`、`Windows`、`X64` も引き続き必要です。 |
| 復旧ガイド | `jobs.worker.with.recovery_url` に、呼び出し元の利用者が読める URL を指定します。省略時は、保留された Issue の結果コメントに再実行手順が入ります。 |

定期実行も使う場合は、呼び出し元の `on` を次のように設定します。この例の起動予定は毎時17分で、既定ブランチの定義を使います。 [GitHub の定期実行の仕様](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#schedule)

```yaml
on:
  workflow_dispatch:
  schedule:
    - cron: '17 * * * *'
```

Windows 版 Scheduler への本番移行は未承認です。導入先ごとに[移行判定と切り戻し手順](../GitHubActionsScheduler/docs/operations.md)を確認してください。呼び出し元の `schedule` と Scheduler の定期送信を同時に有効にしないでください。

## 起動や PR 作成に失敗したとき

| 症状 | 確認する場所 |
| --- | --- |
| `Run workflow` が表示されない | 呼び出し元の既定ブランチに呼び出し側 YAML があり、`on.workflow_dispatch` が定義されているか確認します。 |
| 再利用ワークフローを読み込めない | `uses` の所有者、リポジトリ、ファイルパス、参照先のブランチまたは SHA を確認します。共有元の Access 設定と、呼び出し元の Actions ポリシーも確認します。 |
| ジョブが待機状態のまま | 呼び出し元に利用可能な Runner があり、要求ラベルが一致するか確認します。同じリポジトリで先行実行がないかも確認します。 |
| `select` が成功して後続ジョブがスキップされる | ログに `Selected issue #番号` があるか確認します。対象 Issue の状態、ラベル、既存 PR を照合します。 [Issue の選定条件](../README.md#動作と運用) |
| `implement` が Codex のログインで停止する | Runner の実行アカウントと、そのアカウントの専用ホームでの ChatGPT ログイン状態を確認します。 [Codex のログイン手順](../README.md#codex-のログイン) |
| `publish` で PR の作成が失敗する | `publish` のログと、呼び出し元の PR 作成許可、`jobs.worker.permissions` を確認します。作業ブランチだけが残った場合は、保留解除の前に復旧手順を確認します。 [再実行と復旧](../README.md#再実行と復旧) |
