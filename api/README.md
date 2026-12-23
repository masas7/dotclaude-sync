# API の定義

エージェントとサーバーの約束（[`openapi.yaml`](openapi.yaml)。OpenAPI 3.1）。

- ログインは ID とパスワード（nslib の JWT）。外部の提供元（GitHub・Google など）でのログインは、あとで足す。そのときもエージェントが話す相手はサーバーだけ
- ログインのあとは `Authorization: Bearer <JWT>` と `X-Device-Id: <このマシンの ID>` を付けて呼ぶ
- 項目名は camelCase
- サーバーの中身（処理の順・DB）はここには書かない。この定義に合わせて作る
- エージェントは、この定義から作った模擬のサーバーでビルド・テストできるようにする

## API の一覧

| API-ID | メソッドとパス | 中身 | 使う人 |
|---|---|---|---|
| API-AUTH01 | `POST /auth/login` | ログイン（ID とパスワード） | エージェント・画面 |
| API-AUTH02 | `POST /auth/refresh` | トークンを取り直す | エージェント・画面 |
| API-AUTH03 | `POST /auth/logout` | ログアウト | エージェント・画面 |
| API-DEV04 | `POST /devices` | このマシンを登録する（ログインのあと） | エージェント |
| API-DEV01 | `GET /devices` | マシンの一覧 | 画面 |
| API-DEV02 | `PATCH /devices/{deviceId}` | マシンの名前を変える | 画面 |
| API-DEV03 | `DELETE /devices/{deviceId}` | マシンを止める | 画面 |
| API-REPO01 | `PUT /devices/me/clones` | このマシンのクローンを送る | エージェント |
| API-REPO02 | `GET /repositories` | リポジトリの一覧（どのマシンにあるか） | 画面 |
| API-SYNC01 | `GET /changes` | 変更を取る（中身つき） | エージェント |
| API-SYNC02 | `POST /files/versions` | 変更を送る（まとめて） | エージェント |
| API-SYNC03 | `POST /devices/me/applied` | 書き戻した版を送る | エージェント |
| API-SYNC04 | `GET /files/{syncFileId}/versions` | ファイルの版の一覧 | 画面・エージェント |
| API-CONF01 | `GET /conflicts` | ぶつかりの一覧 | 画面・エージェント |
| API-CONF02 | `GET /conflicts/{conflictId}` | ぶつかりの中身（候補の中身つき） | 画面・エージェント |
| API-CONF03 | `POST /conflicts/{conflictId}/resolve` | ぶつかりを解く | 画面・エージェント |

パスの頭には `/api/v1` が付く。

## 同期の流れ

```mermaid
sequenceDiagram
  participant A as エージェント
  participant S as サーバー
  A->>S: POST /auth/login（ID とパスワード）
  A->>S: POST /devices（このマシンを登録）
  A->>S: PUT /devices/me/clones（このマシンのクローン）
  loop 常駐
    A->>S: GET /changes?since=N（ほかのマシンの変更）
    S-->>A: 変更（中身つき）・next_since
    A->>A: ファイルに書き戻す
    A->>S: POST /devices/me/applied（書き戻した版）
    A->>S: POST /files/versions（このマシンの変更。もとの版つき）
    S-->>A: 1 件ずつ Accepted / Identical / Conflict
  end
```

- 送るときは、どの版をもとに書き換えたか（`baseVersionNo`）を付ける。今の版と違えば、ぶつかり（`Conflict`）になる
- 初めて同期するマシンは `baseVersionNo` を 0 で送る。サーバーに中身の違う同じファイルがあれば、最初の合流のぶつかりになる
- 消したファイルは、消した印（`isTombstone`）の版で伝える

## lint

```
npx @redocly/cli lint api/openapi.yaml
```

外しているルールと理由は [`redocly.yaml`](../redocly.yaml)。
