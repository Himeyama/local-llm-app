# 開発メモ

## 2026-12-19 MCP の Release ビルド

Windows x64 の .NET 8 ターゲットで、`UseKestrelCore` に設定デリゲートを渡すと CS1501 になった。また `BadHttpRequestException` は HTTP と Kestrel の名前空間で名前が衝突した。Kestrel の登録とオプション設定を `UseKestrelCore()` と `ConfigureKestrel(...)` に分け、例外型を完全修飾した。

## 2026-12-19 MCP の結合検証

- WinUI の試験ビルドを隔離データで起動し、起動時に本番の MCP 起動メソッドを呼び出した。TypeScript MCP SDK で、接続、Origin と Bearer 認証、ツール一覧、模擬推論サーバーの起動・停止、模擬 Gemini の送信・回答・中止、設定更新、作業フォルダーの境界、呼び出し上限を検証した。アプリ終了後にポートが閉じることも確認した。起動用の試験コードは Release から除外した。
- UI Automation から設定ページへの切り替えを確認できなかったため、MCP 管理ダイアログのボタンとトークンのクリップボード操作は未検証。TCP リスナーの列挙は制限下でアクセス拒否になったため、`127.0.0.1` と `127.0.0.2` への接続結果および Kestrel の明示的なバインド設定を確認した。
- 既存の `ChatTests` はジャンクション作成でアクセス拒否になった。`ChatContextTests` は既存の `read_file` が返す続きの案内とテストの期待値が一致せず、途中で停止した。
