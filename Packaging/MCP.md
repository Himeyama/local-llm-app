# アプリ操作 MCP

Local LLM GUI 0.22.0 以降は、同じ Windows PC 上の AI クライアントからアプリを操作できます。

## 接続

1. GUI の「llama-server」設定を開き、「アプリ操作 MCP」の「MCP 接続を管理」から「MCP を開始」を押します。
2. 「接続トークンをコピー」を押し、クライアントの秘密情報または HTTP ヘッダー設定に登録します。トークンは起動ごとに新しく発行されます。停止するか GUI を閉じると失効します。GUI の次回起動時は MCP が停止しています。
3. クライアントで **Streamable HTTP** を選び、URL を `http://127.0.0.1:18765/mcp`、ヘッダーを `Authorization: Bearer <接続トークン>` に設定します。カスタムヘッダーを設定できるクライアントが必要です。

クライアント設定の例です。キー名はクライアントの形式に合わせてください。

```json
{
  "mcpServers": {
    "local-llm-gui": {
      "type": "streamable-http",
      "url": "http://127.0.0.1:18765/mcp",
      "headers": { "Authorization": "Bearer <接続トークン>" }
    }
  }
}
```

待ち受けは IPv4 ループバックの `127.0.0.1:18765` です。接続 URL はこの IP アドレスを使ってください。`Origin` を送信する場合、`http://127.0.0.1:18765` との完全一致が必要です。それ以外の Origin は HTTP 403、認証エラーは HTTP 401 になります。ネイティブクライアントなど Origin ヘッダーを送信しない接続にも、Bearer 認証が必要です。ウェブページからのクロスオリジン接続、OAuth、LAN からの接続には対応していません。

MCP プロトコルの 2025-11-25 と 2025-06-18 をネゴシエートします。POST の要求に JSON で応答し、受理した通知には HTTP 202 を返します。クライアントは POST に `Accept: application/json, text/event-stream` と `Content-Type: application/json` を指定し、初期化後はネゴシエート結果を `MCP-Protocol-Version` に設定します。MCP セッション ID、GET の SSE 購読・再開、サーバー発の通知、resources、prompts は提供していません。MCP の接続が途切れても送信済みチャットは継続します。停止には `chat_cancel` または GUI の停止操作を使います。[MCP Streamable HTTP 仕様](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)

## 操作

| ツール | 操作と条件 |
| --- | --- |
| `app_status` | GUI のページ、選択中のチャット ID、チャットと関連処理の状態を取得します。 |
| `server_status`、`server_start`、`server_stop` | 推論サーバーの接続・起動中・GUI 管理下の状態を取得し、保存済み設定で起動します。起動完了は状態をポーリングします。停止対象は GUI が起動したサーバーです。チャット・調査中の起動と停止は拒否します。推論サーバー自体の LAN 設定は既存設定に従います。 |
| `settings_get`、`settings_update` | プロバイダー、推論レベル、推論表示と、GUI のウェブ・ファイル変更・コマンド権限などを確認します。変更できるのは `showReasoning` と `reasoningEffort` です。`high` は llama.cpp 用で、他のプロバイダーでは `xhigh` を指定します。接続先、API キー、システムプロンプト、権限設定、推論サーバーの構成は変更できません。 |
| `chat_list`、`chat_new`、`chat_select` | 保存済み会話の一覧を取得し、フォルダーなしのチャットを作成したり既存チャットを GUI で選択したりします。切り替え時は GUI の下書き保存に従います。処理中や未送信の画像添付があるときは切り替えを拒否します。 |
| `chat_send`、`chat_result`、`chat_cancel` | 選択中の `chatId` へ本文を送り、返された `turnId` で結果を取得・中止します。結果は `running`、`cancelling`、`completed`、`cancelled`、`failed` のいずれかです。MCP の起動中に受け付けた最近 32 件を参照できます。本文は最大 20,000 文字で、画像添付、スラッシュコマンド、目標進行中の会話への送信、モデルによるツール実行には対応していません。GUI の入力欄と添付画像は MCP 送信に使われません。MCP の応答中は GUI から停止できます。 |
| `chat_history` | GUI と共有する会話のユーザー本文と回答を取得します。推論内容、画像データ、ツール実行履歴は含めません。本文は 32,000 UTF-16 コード単位まで返します。`nextOffset` があれば次ページを取得できます。 |
| `list_directory`、`search_files`、`read_file` | 指定した `chatId` が選択中で、チャットと Git が待機中のとき、ローカル作業フォルダーを参照できます。GUI の作業ツールと同じパス・リンク制限を使います。エディタ上の未保存の内容は含みません。コンテナーの作業フォルダーは対象外です。 |
| `web_search`、`web_read` | GUI のウェブツールが有効な場合に、既存の検索と公開 HTTP/HTTPS ページ参照を使います。検索には既存の Playwright MCP 構成が必要です。 |

ファイルの作成・編集、シェル、共有ブラウザーの操作、Git 操作、コンテナー操作、調査の実行、エディタや端末の直接操作は公開していません。同じトークンで接続するクライアントは、GUI で選択した状態と保存済み会話を共有します。ツール呼び出しはサーバー全体で毎分 120 回まで受理し、超過時は HTTP 429 を返します。

## 接続の確認

リポジトリのルートから、環境変数 `LOCAL_LLM_GUI_MCP_TOKEN` にトークンを設定したシェルで以下を実行します。テストは同梱依存の TypeScript MCP SDK をクライアントとして使います。

```powershell
node tests/McpClientSmoke.mjs
```
