# Windows Runner の MVP 構成

## 現在の構成

- 非公開リポジトリ専用の Runner を使用する。全ジョブが `self-hosted`、`Windows`、`X64`、`codex-issue` のラベルを要求する。
- Windows 上の通常プロセスとして起動し、ジョブ間でホストと実行アカウントを共有する。起動、停止、復旧は [README の Runner 手順](../README.md#windows-self-hosted-runner)を参照。
- Codex CLI は Runner の実行アカウントの `%LOCALAPPDATA%\codex-issue-worker` を使い、ChatGPT 認証で実行する。

## サンドボックスと永続 Runner の制約

Runner と同じ Windows ホスト・アカウントで、実ジョブと同じ Codex CLI 0.171.0 の `codex sandbox` を使い、`unelevated`、`workspace-write`、`network_access=false` を指定した。認証情報を入れていない一時ホームとダミーファイルで、通常の Node.js 実行とサンドボックス内の実行を照合した。使用した一時フォルダは削除した。
| 操作 | 通常の Node.js 実行 | サンドボックス内 |
| --- | --- | --- |
| 作業フォルダにファイルを作成 | 成功 | 成功 |
| 作業フォルダ外のダミーファイルを読む | 成功 | 成功 |
| 作業フォルダ外にファイルを作成 | 成功 | 拒否（`EPERM`） |
| `https://github.com/` に HTTPS HEAD を送信 | HTTP 200 | HTTP 200 |
ファイルと通信の確認は Runner と同じアカウントからの診断実行で行った。実ジョブで確認した範囲は作業フォルダ内のファイル作成から公開まで。作業フォルダ外への書き込み拒否は上記のパスで確認した結果で、読み取りやネットワークへのアクセスが残る前提で運用する。[OpenAI の Windows サンドボックス資料](https://developers.openai.com/codex/windows)

永続 Runner にはジョブ間のホスト隔離がなく、ファイルやプロセスが後続ジョブに残り得る。信頼できる Issue だけを対象にし、同じアカウントに不要な認証情報を置かない。
