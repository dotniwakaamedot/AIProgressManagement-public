# GitHub Actions Scheduler 開発ガイド

Dispatcher は GUI なしで動作します。**Dispatcher の引数なし起動は定期判定を実行し、条件を満たすと GitHub に送信します。** 動作確認には `--help` を使ってください。GUI は同じ設定と判定処理を使います。既存ワーカーの定期実行は変更せず、本番との二重起動を避けてください。

## ビルドと動作確認

Windows 11 と .NET 10 SDK を使用します。初回はテスト用 NuGet パッケージの復元が必要です。リポジトリ直下から実行します。

```powershell
Set-Location GitHubActionsScheduler
dotnet build
dotnet test
dotnet test tests/Scheduler.Editor.Tests -c Release
dotnet test tests/Scheduler.Monitor.Tests -c Release
dotnet run --project src/Scheduler.Dispatcher -- --help
dotnet run --project src/Scheduler.GUI -- --smoke-test
```

GUI は `--smoke-test` で空の一覧を描画後に閉じます。運用データの読み書きや GitHub 通信、Windows タスクの登録はしません。Core とそのテストは `net10.0` で WPF に依存しません。編集・監視の WPF 試験はソリューションとは別に実行します。

## Release 版の配置と更新

実行ファイルは同梱していません。Windows x64 と .NET 10 SDK で下記のスクリプトを実行し、`bin` に GUI と Dispatcher を生成します。実行先には .NET 10 Desktop Runtime が必要です。Windows タスクには生成した `Scheduler.Dispatcher.exe` を指定します。

更新時は登録済みの Windows タスクを無効化し、Dispatcher の終了を確認して GUI を閉じてから再ビルドします。更新後に動作を確認し、更新前に有効だったタスクだけを再度有効にします。

ソースを変更した場合は、Windows x64 の .NET 10 SDK で次の手順を実行します。以下のコマンドは `GitHubActionsScheduler` から実行します。

```powershell
.\Publish-Release.ps1
Get-ChildItem .\bin
```

スクリプトは GUI と Dispatcher を Release 構成で発行し、両方の発行に成功してから配布ファイルを更新します。依存関係の復元済み環境では `-NoRestore` を指定できます。配布時は実行ファイル、必要な DLL、実行時の JSON、YamlDotNet のライセンスを含めます。生成物は Git の管理対象外です。依存関係が変わった場合は配布リスト、ライセンス、`.gitignore` を確認します。旧版のサブフォルダー、PDB、個人設定、ログは配布に含めません。

## Dispatcher の導入と復旧

### 配布と初期化

Windows タスクからの引数なし起動ではコンソールを開きません。引数付きの手動コマンドは既存の端末やリダイレクト先に出力します。PowerShell では実行ファイルを直接呼ぶと終了前にプロンプトが戻ることがあります。以下の例では `| Out-Host` を付けて完了を待ち、直後に `$LASTEXITCODE` を確認できます。

管理と実行に同じ通常権限の Windows ユーザーを使い、信頼できるユーザーだけが配布先に書き込めることを確認します。

```powershell
$bin = (Resolve-Path -LiteralPath '.\bin').Path
$dispatcher = Join-Path $bin 'Scheduler.Dispatcher.exe'
& $dispatcher --help | Out-Host
```

新規導入時だけ `& $dispatcher --init | Out-Host` で空の保存先 `%LOCALAPPDATA%\GitHubActionsScheduler` を初期化します。既存データの欠落・破損時には初期化しません。隔離試験では先頭に `--data-dir <専用ディレクトリの絶対パス>` を付け、初期化から各呼び出しまで同じ場所を指定します。Windows タスクの管理には指定できません。保存先の変更だけでは送信を防げません。

初期化直後のタスクは 0 件です。設定は GUI から編集します。サンプルファイルで運用中の状態を上書きしないでください。

### GUI の配布と操作

Windows 11 に .NET 10 Desktop Runtime を用意します。上記の Dispatcher と**同じ版を同じ専用フォルダー**に配布します。実機試験は検証専用の Windows ユーザーで実施してください。GUI は `--data-dir` を受け付けず、現在のユーザーの定期実行と保存先を共有します。

```powershell
$bin = (Resolve-Path -LiteralPath '.\bin').Path
$gui = Join-Path $bin 'Scheduler.GUI.exe'
& $gui --smoke-test
$env:GAS_GITHUB_HOST = 'github.com'
$env:GAS_GH_PATH = 'C:\Program Files\GitHub CLI\gh.exe'
& $gui
```

1. 初回のみ、空の保存先を画面のボタンまたは上記の `--init` で初期化します。読み込めない既存データは保全し、権限と整合性を確認してください。
2. 「リポジトリ共通設定」→「リポジトリを登録」でホスト名を確認し、オーナー（ユーザー名または組織名）を入力します。「一覧を取得」を押してリポジトリ名を選び、上限と待機の扱いを設定して保存します。「スケジュール」で対象・予定を保存します。Inputs に秘密情報を入れないでください。再起動して一覧を確認します。起動時と保存直後は通信しません。「再読込」で GitHub の稼働と予約を集計し、取得できない枠は「未取得」と表示します。
3. 「監視と操作」で対象を選び「gh の接続を確認」を押します。Runner の照会結果と送信権限は別に確認します。下記の送信しない判定と実行環境の確認を済ませてください。
4. **「今すぐ実行」は実送信です。** 無害な対象を確認してから操作し、判定日の UTC 日付で「実行履歴」を開きます。受付と完了は別に表示されます。結果不明時は再送を控え、「保留の確認」で期限超過分を照合します。根拠が得られるまで解決を確定しないでください。
5. 「Windows タスク」で登録先と実行ユーザーを確認します。登録すると毎分の判定が始まります。GUI を閉じても定期実行は続きます。無効化、有効化、解除の各操作後に状態を確認します。接続設定が無効でも登録済みの同一定義の停止・解除ができます。

「一覧を取得」は `GAS_GITHUB_HOST` と一致するホストに、`GAS_GH_PATH` の GitHub CLI で接続します。本人と組織は閲覧権限のある非公開リポジトリも、他の個人は公開分のみ表示します。候補にない場合はリポジトリ名を直接入力できます。オーナーを空欄にして `owner/repo` を貼り付ける方法も使えます。

「スケジュール」→「新規登録」または「編集」では、次の手順で対象と時刻を指定します。

- リポジトリを選び「GitHub から取得」を押すと、有効な Workflow、ブランチ、タグを選択できます。空欄の場合、Ref に既定ブランチ、候補が1件なら Workflow にそのファイルを設定します。名称は選択した Workflow 名から変更できます。手入力も可能です。
- 「入力項目を取得」で、既定ブランチと指定した Ref の手動実行対応を確認します。選択肢、真偽値、環境はリストで選び、文字列と数値は直接入力します。省略した項目には Workflow 側の既定値が使われます。GitHub 側の定期実行の警告が出たら、有効にする前に重複を確認してください。対象を切り替えても入力済みの JSON は残るため、内容を確認してください。
- 「入力項目はありません」と表示された場合、Inputs は空の JSON オブジェクトのままで構いません。取得に失敗した場合は、表示された理由と HTTP ステータスを確認してください。候補と入力項目の取得では一時的な通信切断や一部のサーバーエラーに限り、失敗した読み取りを1回だけ再試行します。Workflow の起動を再送することはありません。
- 「一定間隔」では分または時間を選びます。候補以外の整数も入力できます。「初回日時を指定」をオンにすると、カレンダーと時・分で開始日時を選べます。指定しなければ有効化から1間隔後、過去の日時なら指定した間隔に沿った次の予定から開始します。「毎日」では時・分を選びます。どちらも PC の現地時刻で表示し、初回日時は UTC に変換して保存します。

「実行中」列の「未取得」には権限不足などの取得失敗理由が付きます。レート制限を受けた場合、他の処理が保存先を使用中なら解除時刻を保存できるまで待ちます。再読込が終わるまで GUI を閉じないでください。

編集中に定期判定などで保存版が変わった場合は、入力を控えて再読込します。長い編集は必要に応じて定期起動を無効化し、再開前に回収設定を確認してください。手動確認後に設定世代が変わった場合も、送信を止めて対象を再確認します。

### 送信しない接続確認と判定

この PC で `github.com` を使う場合は、リポジトリ直下から次のスクリプトを実行します。現在の Windows ユーザーと実行中の PowerShell の `GAS_GH_PATH` と `GAS_GITHUB_HOST` を設定します。既存の値は上書きされます。設定後は Scheduler を閉じ、同じ PowerShell から起動し直してください。

```powershell
.\scripts\Set-SchedulerEnvironment.ps1 -WhatIf
.\scripts\Set-SchedulerEnvironment.ps1
```

標準のインストール先と異なる場合は `-GhPath` で信頼できる `gh.exe` の絶対パスを指定します。`-ProcessOnly` は現在の PowerShell とそこから起動するプロセスだけに適用し、ユーザー設定を保存しません。スクリプトは GitHub へのログインや送信、Windows タスクの登録を行いません。

実行ユーザーで GitHub CLI の認証と安全な保管先を確認します。承認済みのホスト名と信頼できる `gh.exe` の絶対パスを設定します。下記は対話シェル用の例です。タスク ID は登録済みの無害な検証対象に置き換えてください。

```powershell
$env:GAS_GITHUB_HOST = 'github.com'
$env:GAS_GH_PATH = 'C:\Program Files\GitHub CLI\gh.exe'
$taskId = 'check-001'
& $dispatcher --diagnose $taskId | Out-Host
& $dispatcher --manual $taskId --dry-run | Out-Host
& $dispatcher --dry-run | Out-Host
```

診断は対象 Workflow、ref、入力などを確認します。読み取り成功時も送信権限は未確定です。`--dry-run` は手動または定期の共通判定を行います。どちらも POST せず、定期予定や予約を消費しません。実際の GET で受けたレート制限は保存されることがあります。定期の対象がない場合は判定も 0 件です。

**シェルでの環境変数の変更は Windows タスクに引き継がれる保証がありません。** 同じ 2 変数を実行ユーザーの環境にも設定し、[移行前の検証](docs/operations.md#本番移行前の必須試験)で、タスク内でも環境変数と認証を確認します。トークンをコマンド、タスク定義、設定やログに残さないでください。

### 手動送信と Windows タスクの管理

以降の送信・登録は、承認済みの検証環境で全タスクの対象、予定、共通上限と他の起動経路を確認してから行います。本番の Codex ワーカーや再利用側は試験に使いません。登録・有効化は配布先の `Scheduler.Dispatcher.exe` を直接起動してください。`dotnet Scheduler.Dispatcher.dll` では登録できません。

| 操作 | PowerShell | 確認事項 |
|---|---|---|
| 手動送信 | `$requestId = [Guid]::NewGuid()` の後に `& $dispatcher --manual $taskId --request-id $requestId \| Out-Host` | `--request-id` を省略すると毎回別の要求になる。同一要求は同じ ID で照合し、応答不明なら再送しない。定期予定は維持 |
| 状態照会 | `& $dispatcher --status \| Out-Host` | 登録前・各操作後に状態を照合。未登録を正常に確認した場合も `Missing` で終了コード 6 を返す |
| 登録 | `& $dispatcher --register \| Out-Host` | 新規登録で次の分から毎分、引数なしで起動。同じ登録の再要求では無効状態を維持 |
| 停止 | `& $dispatcher --disable \| Out-Host` | 次回以降の定期起動を停止。実行中の処理と GitHub 上の Run は別に確認 |
| 再開 | `& $dispatcher --enable \| Out-Host` | 復旧後に有効化。未処理分の回収設定を確認 |
| 解除 | `& $dispatcher --unregister \| Out-Host` | 元の配布場所から実行し、再照会で `Missing` を確認 |

[Windows タスク](tests/Scheduler.Core.Tests/WindowsTasks/README.md) は `GitHubActionsScheduler.Dispatcher` の 1 件です。現在の対話セッションを使い、ログオフ中・再起動後のログオン前は動作しません。同名の別定義や別ユーザーのタスクは変更しません。照会・停止・解除には GitHub 接続設定は不要です。

### 終了コードと復旧

各コマンド直後の `$LASTEXITCODE` を確認します。定期・手動は Workflow の完了を待たずに終了します。`state.json` の `lastStartedAtUtc` と `lastSucceededAtUtc` は Dispatcher の処理開始・正常終了時刻です。各判定の受理結果と、後続起動で追跡する Run の状態・結論は保存先の[日別履歴](src/Scheduler.Core/History/README.md)（`history/yyyy-MM-dd.jsonl`、元の判定日の UTC）で判定 ID ごとに確認します。

| コード | 意味と対応 |
|---|---|
| 0 | 処理完了。見送りも含むため、個々の判定結果と理由を確認 |
| 1 / 2 | 予期しないエラー / 不正な引数・要求。`--help` とタスク ID を確認 |
| 3 | 排他競合または定義の競合。先行処理や登録内容を確認し、ロックファイルを削除しない |
| 4 | 保存・履歴の失敗。原本を保全し、書き込み権限、空き容量、設定世代と未記録履歴を確認 |
| 5 | 診断・API・認証・送信の失敗、または送信結果不明。別のリポジトリで受理済みの可能性もあるため、一括再実行しない |
| 6 / 7 | Windows タスク未登録・操作の失敗 / 環境設定の不備。想定どおりの未登録を除き、実行ユーザー、パス、環境変数を確認 |

異常終了や応答喪失時は `--disable` と `--status` で定期起動を止めたことを確認し、手動送信も控えます。状態・履歴と GitHub の対象、ref、時刻、Run ID を照合します。ID が不明なら候補数や期限だけで予約を消さず、[保留の解決](#呼び出しとテストの境界)まで維持します。CLI に強制解除機能はありません。整合性を回復したら `--diagnose` と `--dry-run` で再確認し、`--enable` 後の `--status`、次回の判定と追跡結果を照合してください。

## 実装と接続先

下表の Core と GUI はそれぞれ `src/Scheduler.Core` と `src/Scheduler.GUI` を表します。共有の [Core/Contracts](src/Scheduler.Core/Contracts) を変更する場合は先に関係者と合意します。

| 実装先 | 使用する契約・接続点 |
|---|---|
| `docs/acceptance.md`、`docs/scenarios/` | 実機の前提検証と受け入れ試験設計を分離 |
| Core/Scheduling | `IScheduleCalculator` の保存時の再計算と予定判定 |
| Core/Storage | `ISchedulerStore` と `IStoreSession` による排他と永続化 |
| Core/GitHub | `IGitHubClient` の診断、稼働取得、Run 照会、送信 |
| Core/Capacity | `ICapacityEvaluator` のリポジトリ単位の枠判定 |
| Core/WindowsTasks | `IWindowsTaskManager` の登録、切替、照会、解除 |
| GUI/Schedules、GUI/RepositorySettings | 設定編集ビューを `MainWindow` の `EditorHost` に表示 |
| Core/History | `IHistoryStore` の日別追記と読み取り |
| Core/Dispatching | `IDispatcher` と `IReservationReconciler` による共通判定と保留解決 |
| GUI/Monitoring、GUI/Operations | 監視・操作ビューを `MainWindow` の `MonitorHost` に表示 |
| `src/Scheduler.Dispatcher/Program.cs` | 実サービスと `TimeProvider.System` を組み立て、要求を Dispatcher に渡す |
| GUI/App.xaml.cs、GUI/MainWindow.xaml、GUI/Operations、GUI/Schedules | GuiServices から両画面にサービスを渡し、手動操作も Dispatcher で判定 |
| 総合試験と運用手順 | 実機結果を記録して移行可否を判断 |

Core のテストは `tests/Scheduler.Core.Tests/` 以下の担当と同名のディレクトリに追加します。SDK が C# と WPF のファイルを自動収集するため、通常はプロジェクトやソリューションへの追記は不要です。画面試験で Core に WPF 参照を追加しないでください。

## データ契約 v1

[examples/v1](examples/v1) は架空のデータです。実行ファイルやサンプルの場所を運用データの保存先に使わず、GUI と Dispatcher は同じユーザーの同じデータディレクトリを使用します。

- [schedules.json](examples/v1/schedules.json) では不変のタスク ID と、ホスト・owner/repo・Workflow・ref を含む対象を分けます。時間間隔も分に換算し、初回の省略は `firstRunAtUtc` の省略または null です。日次は Windows の現地時刻、`Utc` で終わる日時は UTC オフセット 0 とします。Inputs に秘密情報を入れません。
- [repository-settings.json](examples/v1/repository-settings.json) は共通上限と待機の扱いを保持します。ホストとリポジトリ名は比較前に正規化します。
- [state.json](examples/v1/state.json) は次回予定・予約・追跡中の Run・未記録の履歴などを一体で保持します。3ファイルの `generation` は共通の設定世代、`revision` は状態更新ごとの版です。設定保存は最新状態を読み直し、世代と版を照合します。設定を削除しても既存予約の対象は保持します。
- [日別履歴の1行](examples/v1/2026-12-13.jsonl) は 09:00 から5分間隔で 09:17 に復帰した例です。4件中3件をまとめ、09:15 分を判定し次回は 09:20 です。判定 ID で予約や追跡記録と結びます。受理時点では最終結果は未確定です。Inputs や生の CLI 出力を履歴に渡さず、保留解決の理由も秘密情報を除いて記録します。
- [activity.json](examples/v1/activity.json) はその後に Job が見えた時点のテスト用 API 取得結果です。保存ファイルには含めません。

JSON は `SchedulerJson.Options` で読み書きします。必須引数の欠落、未知のメンバー、重複キーなどはデシリアライズ時に拒否します。列挙値には大文字・小文字を含めて定義名と一致する単一の文字列を使います。複数名の合成や数値は受け付けません。スキーマ番号、値域、時刻、参照整合性の検証は Core/Storage、時刻の計算は Core/Scheduling で実装します。

## 呼び出しとテストの境界

1. `TryAcquireAsync` の null は排他競合です。取得したセッションは `await using` で解放し、新規初期化と既存データの読み込みを区別します。保存・履歴の失敗は例外を呼び出し側に伝え、新規送信を止めます。
2. 定期はタスク ID と予定 UTC、手動は要求 ID で重複を判定します。手動と `DryRun` では定期予定を消費しません。模擬判定では予約保存や送信を行わず、結果が空の場合も `DispatchReport.DryRun` を true にします。起動可能なら `WouldDispatch` と理由 `DryRun` を返し、Run ID・状態・結論は null にします。見送り時は通常の見送り理由を返します。
3. `ApiRead<T>` は `Complete` かつデータありの場合だけ完全な結果として扱います。未取得の枠内訳は null です。任意の Runner 取得は独立させます。予約と処理状況を保存してから送信し、受理後の反映待ちと結果不明を区別します。期限だけで再送しません。
4. 応答喪失で Run ID が不明なら、`FindRunCandidatesAsync` に予約時の対象と作成日時の範囲（UTC、開始を含み終了を含まない）を渡します。完了済みも含む `workflow_dispatch` の候補を `ReservationReview.Candidates` に渡し、部分取得と候補なしを区別します。候補が1件でも自動で紐付けず、0件でも未受理と断定しません。保留解決の `LinkRun` は確認済み Run ID が必要です。`ConfirmNotAccepted` は未受理を確認した場合だけ指定し、どちらも理由を記録します。

テストでは実装クラスのコンストラクターに必要なインターフェースを渡します。例えば Dispatcher の試験では `IGitHubClient` を送信回数を数える偽物に、`ISchedulerStore` を書き込み時に例外を返せるメモリ内実装に差し替えます。固定日時と明示したタイムゾーンを予定計算に渡し、保存失敗時の送信が0件かをネットワークなしで検証できます。[ContractTests.cs](tests/Scheduler.Core.Tests/ContractTests.cs) がサンプルの往復と関連 ID の確認例です。
