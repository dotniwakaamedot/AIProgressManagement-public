# Windows Runner の自動起動と復旧

対象は非公開の導入先で Windows の通常プロセスで動かす登録済みの永続 Runner。Windows のタスク スケジューラが、登録したユーザーのログオン中に1分間隔で起動を試みる。初回は登録の約1分後、再ログオン後は次の起動機会に動く。ログオン前、ログオフ中、スリープ中、PC 停止中は監視も復旧もできない。再起動後も同じユーザーのログオンが必要になる。

このタスクはローカルの `run.cmd` だけを起動する。このリポジトリのワーカーは手動起動のみで、Windows 版 Scheduler の Dispatcher や Actions の再送は使わない。

## 設定する前に

- Windows PowerShell 5.1 で、`.runner` の所有者かつ Codex にログインしたユーザーとして実行する。通常権限の対話セッションを使い、パスワードは保存しない。サービス登録、別の自動起動、手動実行中の `run.cmd` と併用しない。切り替え時は処理中のジョブを待ち、手動コンソールを終了する。
- [管理スクリプト](../scripts/Manage-RunnerAutostart.ps1)は、実行ユーザーと管理者だけが変更できる固定の場所に置く。タスクは登録時のファイルを毎回実行する。ジョブのチェックアウト先、ブランチを切り替える場所、共有の書き込み可能な場所は避ける。Runner の登録先とスクリプトのパスに `%` や単一引用符を含めない。
- Settings → Actions → Runners で登録名とラベルを照合する。Actions で待機中、実行中の実行 ID とジョブを控える。**起動すると待機ジョブが動き出す。** 本番の停止や再送で試験しない。

## 登録・手動起動・確認

以下の2つのパスを実際の配置に合わせる。`Install` は同名タスクを上書きしない。タスク名はインストール先で決まる。

```powershell
$manager = 'C:\Example\RunnerTools\Manage-RunnerAutostart.ps1'
$runner = 'C:\Example\Runner'
& $manager -Action Status -RunnerDirectory $runner
$installed = & $manager -Action Install -RunnerDirectory $runner
$installed
```

`Installed` と `Enabled` がともに `True`、`Account` が登録時のユーザーであることを確認する。解除に使う `InstallationId` を控える。次の起動機会を待てばよい。すぐに起動する場合だけ次を実行する。

```powershell
& $manager -Action Start -RunnerDirectory $runner
& $manager -Action Status -RunnerDirectory $runner
Get-Content -LiteralPath "$runner\_diag\autostart.log" -Encoding UTF8 -Tail 10
```

自動と手動は同じタスクを使う。実行中の追加起動は `IgnoreNew` で無視し、`run.cmd` の終了までファイルを排他使用する。起動前に対象ディレクトリの Listener、Worker、サービスを確認し、パスを識別できない場合も起動を見送る。**設定中に直接 `run.cmd` を起動しない。** 直接の同時起動は排他制御を通らない。

## 停止を検知したとき

1. タスク スケジューラと `Status` の `Processes`、`_diag\autostart.log` を見る。監視は Runner 上のジョブに依存しない。`run.cmd` の終了を時刻付きで記録し、終了コードが 0 でもタスク結果は 1 とする。次の起動機会に再確認し、Worker が残っていれば待つ。起動を繰り返すときは下記の解除手順で止め、診断ログ、登録、アカウント、ネットワークを調べる。
2. プロセスの存在だけではオンラインと判断できない。GitHub 側の `Idle` または `Active` と対象名を確認する。ネットワーク断やハングでプロセスだけが残る場合、自動では強制終了しない。実行中ジョブを保護し、`_diag` と GitHub 側の状態を照合する。
3. 復帰前と同じ実行 ID のジョブが対象 Runner で進むことを確認する。待機中・処理中は手動 dispatch、再実行、ラベル変更をしない。失敗やキャンセルで終了した場合のみ [再実行と復旧](../README.md#再実行と復旧) に沿って判断する。

## 解除して手動運用に戻す

```powershell
& $manager -Action Remove -RunnerDirectory $runner -InstallationId $installed.InstallationId
& $manager -Action Status -RunnerDirectory $runner
```

別セッションでは `$installed.InstallationId` の部分に登録時に控えた ID を指定する。Runner の移動や再登録の前に、登録時と同じユーザー、同じパスで解除する。実行者の SID、起動内容、Runner の登録情報、設定ごとに異なる ID が一致したタスクだけを解除する。`Installed=False` を確認する。Runner の登録・認証情報や診断ログは残る。実行中のプロセスに停止命令は送らない。ジョブがないことを確認してログオフし、再ログオン後に `Processes` が空であることを確かめてから [手動起動](../README.md#windows-self-hosted-runner) に戻す。

## 検証方法と記録

- ローカルでは `powershell.exe -NoProfile -File .\scripts\Test-RunnerAutostart.ps1` を実行する。Windows 標準のタスク定義をメモリ上に作成し、登録・起動・削除とプロセス一覧は模擬し、試験用バッチを実行する。実タスクの発火や GitHub との通信は含まない。
- 末尾に `-CheckProcesses` を付けると、タスク定義と同じコマンドを複数の Windows PowerShell プロセスで実行する。子プロセスでは実際のプロセス一覧を読み取り、一時フォルダー内の試験用バッチに対して起動の競合、異常終了の記録、次回起動を確認する。

### 検証専用 Runner での手順

1. 固有名と専用ラベルだけを持つ Runner を別ディレクトリに登録する。本番の `codex-issue` ラベルは付けない。検証ブランチのジョブは専用ラベルだけを要求し、`permissions: {}` で Runner 名と試行番号を確認する。
2. `Install` 後に自動でオンラインになること、`Start` を重ねても Listener が1つであることを確認する。まず正常時に検証ジョブを1件実行し、対象 Runner で成功したことを確認する。
3. アイドルで Worker がいないときに限り、パス・所有者・PID を照合した検証用 Listener を異常終了させる。終了記録とプロセスの不在を確認し、GitHub の Runner 一覧 API でも **`status=offline` かつ `busy=false`** になるまで待つ。条件がそろう前に復帰したら、その状態で停止中の試験ジョブを送らない。
4. 停止中に同じワークフローで復旧用ジョブを1件だけ投入し、`queued` の実行 ID、ジョブ ID と試行番号を控える。復帰後は待ち受け開始とジョブ開始を分けて記録する。再送せず、控えた ID と試行番号のまま対象 Runner が1回だけ処理したことを照合する。
5. 検証用タスク、Runner、ブランチ、フォルダーは所有者と登録内容を照合して解除し、不在を再確認する。試験と片付けは別々に記録する。
