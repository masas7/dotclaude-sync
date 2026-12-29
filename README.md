# dotclaude-sync

Claude Code のローカルの設定・メモリーを、マシン間で同期・引っ越しするツール。

> **状態: 設計中（2026-12）。** まだ動くものはありません。2027 年の早い時期の公開を予定しています。

## なぜ作るか

Claude Code には、マシンの中にだけ置かれて、どこにも同期されないファイルがあります。

- ユーザー全体の指示・設定（`~/.claude/CLAUDE.md`・`settings.json`・スキル など）
- 案件ごとのメモリー（`~/.claude/projects/<フォルダ名>/memory/`）
- 案件のリポジトリの中の、コミットしないファイル（`CLAUDE.local.md`）

これらは使うほど育つ「Claude に覚えておいてほしい情報」ですが、マシンを複数台使うと 1 台に閉じてしまいます。dotclaude-sync は、**どのマシンで作業しても、同じ蓄積が使える状態**にします。

## 使い方は 2 つ

| 使い方 | 中身 |
|---|---|
| 同期（常に） | 複数のマシンで、同じ蓄積を使い続ける |
| 引っ越し（1 回だけ） | 今のマシンの蓄積を、新しいマシンへ移す |

## しくみ

- このリポジトリは **エージェント**（利用者のマシンで常駐するプログラム）です。Windows と Linux に対応する予定です
- エージェントは git のクローンを見つけ、**リモートの URL で「同じリポジトリ」を見分けます**。マシンごとにクローンの置き場所が違っても、同じ案件のメモリーとして扱えます
- 変更をサーバーへ送り、ほかのマシンの変更を書き戻します。サーバーはサービスとして提供します（接続先は設定で変えられます）
- ログインは ID とパスワードです。GitHub などのアカウントでのログインは、あとで足す予定です
- 同期するのは許可した一覧のファイルだけです。**認証情報（`.credentials.json` など）は送りません**
- サーバーが中身を読めない形（エンドツーエンドの暗号化）を検討しています

エージェントのソースはすべて公開し、誰でもビルドして中身を確かめられるようにします。

## 使い方（ログイン）

```
dotclaude-sync login --server https://sync.example.com/api/v1   # ID とパスワードを聞かれる（パスワードは表示しない）
dotclaude-sync status                                          # 接続先・このマシンの ID・ログインしているか・期限
dotclaude-sync logout                                          # サーバーのセッションを止め、保存したトークンを消す
```

- `--server` は API のベースの URL（`/api/v1` まで）。最初の 1 回だけでよく、覚えておく
- ログインのあと、このマシンを登録する（2 回目からは同じマシンの ID を使う）
- パスワードは保存しない。コマンドの引数でも受け取らない。スクリプトからは `--user <ID> --password-stdin` で、標準入力の 1 行目から渡す
- 保存する場所: Windows は `%APPDATA%\dotclaude-sync\`、Linux は `$XDG_CONFIG_HOME/dotclaude-sync/`（無ければ `~/.config/dotclaude-sync/`）。環境変数 `DOTCLAUDE_SYNC_CONFIG_DIR` で変えられる
  - `settings.json`: 接続先とマシンの ID
  - トークン: Windows は DPAPI で暗号化した `tokens.dat`、Linux は所有者だけが読める（0600）`tokens.json`
- `status` はトークンを表示しない

## 使い方（同期の対象の一覧）

```
dotclaude-sync files                      # 同期の対象のファイルと、そのハッシュを一覧にする（読むだけ）
dotclaude-sync files --json files.json    # 機械向けの JSON も書き出す
```

- クローンを探す場所は `scan` と同じです（`--root`・`--skip` も同じ）。`~/.claude` の場所は `CLAUDE_CONFIG_DIR` で変えられます
- スコープ（ユーザー全体・案件のメモリー・案件の `CLAUDE.local.md`）ごと、リポジトリ（そろえたリモートの URL）ごとに、相対パス・大きさ・ハッシュ・改行・BOM・どのクローンのものかを出し、最後に集計を出します
- ハッシュは、UTF-8・BOM なし・改行 LF にそろえてから取る SHA-256 です。`settings.json` は `hooks` と `statusLine` を外してから取ります
- サーバーへは送りません。ファイルも書きません（`--json` を除く）。`.credentials.json` と `~/.claude.json` は開きません
- 1 MiB を超えるファイル・テキストでないファイル・git に入っている `CLAUDE.local.md` は、送らない印を付けて出します

## API

エージェントとサーバーの約束は [api/](api/README.md)（OpenAPI 3.1）。

## ライセンス

未定。

## 注意

dotclaude-sync は個人のプロジェクトで、Anthropic の公式のツールではありません。Anthropic とは関係ありません。
