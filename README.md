# ScenarioOnDrive

Google ドライブ上にアップロードした展開済み BVE Trainsim（5.8 / 6）シナリオフォルダから、**プレイに必要なファイルだけを自動解析・オンデマンド取得**して遊べる BveEX 拡張機能です。

99GB 規模のシナリオコレクションを丸ごとローカルに置かなくても、プレイ時に必要分だけ取得し、**プレイ終了後にキャッシュを自動削除**（学習済みの追加同期ルール・メタデータインデックス・信頼済み DLL ハッシュのみ保持）できます。

詳細な設計・制約・対策は [docs/DESIGN.md](docs/DESIGN.md) を参照してください。

---

## 特長

- **BVE6（x64）/ BVE5.8（x86）両対応**（`AnyCPU` / `.NET Framework 4.8`）
- **外部ヘルパー `.exe` 分離構成**により、`BveTs.exe` 内の依存 DLL 衝突（Assembly Hell）を回避し、終了直後のロックされた `.dll` キャッシュ削除を実現
- **BYOC（Bring Your Own Credentials）＋ OAuth 2.0（PKCE / `drive.readonly`）**で非公開・限定公開フォルダに対応（トークンは Windows DPAPI で暗号化保存）
- **BVE5/6 参照グラフ自動解析**
  - シナリオ（`|` 区切り重み付き複数候補対応）、マップ（`include`・単純 `$var` 展開・`Train.Add`・`BveEx.MapPlugin.Load*`）、ストラクチャ／サウンドリスト、テキスト＆バイナリ `.x`、`.csv` / `.b3d`、車両、パネル、車両サウンド、`detailmodules*.txt`、`MapPluginUsing.xml` / `VehiclePluginUsing.xml`、`BveEx.RichLoad` XML
  - 文字コード 3 段判定（BOM → ヘッダー `:shift_jis` 等 → 厳密 UTF-8 → CP932 フォールバック）
- **静的解析できないファイルへの対策**
  - 上限ガード付きプラグイン親フォルダ自動同期（`Ats` / `MapPlugins` / `BveExPlugins` 等）
  - 学習済み追加同期ルールの永続化（実ファイル削除後も 2 回目以降は最初から過不足なく取得）
  - 右クリックメニュー／ランチャーからの「車両フォルダ丸ごと同期」「路線フォルダ丸ごと同期」
- **セキュリティ確認**
  - `.dll` / `.exe` 等の新規・ハッシュ変更を検出して起動前に確認ダイアログを表示
  - `Zone.Identifier`（Mark of the Web）除去、XML の DTD 禁止（XXE 防御）、パストラバーサル防御
- **既存アップデータとの互換性**
  - BveEX の `UpdateChecker` 等の通知ダイアログ型プラグインはそのまま動作します。Google ドライブ側を更新すると次回プレイ時に最新版が自動取得されます。

---

## プロジェクト構成

```text
ScenarioOnDrive/
├── ScenarioOnDrive.sln
├── docs/DESIGN.md
├── src/
│   ├── ScenarioOnDrive.Core/     # netstandard2.0 (NuGet 依存ゼロ)
│   ├── ScenarioOnDrive.Helper/   # net48 WinForms (ランチャー / 認証 / 削除 watchdog)
│   └── ScenarioOnDrive.Plugin/   # net48 BveEX 拡張機能 (外部依存ゼロ)
└── tests/
    └── ScenarioOnDrive.Tests/    # net8.0 自己完結テストランナー
```

---

## ビルド方法

### Windows（フルビルド：Helper + Plugin + Core + Tests）

Visual Studio 2022（.NET デスクトップ開発 + `.NET Framework 4.8 Targeting Pack`）または .NET SDK でビルドします。

```powershell
dotnet build ScenarioOnDrive.sln -c Release
```

### Linux（Core + 自動テスト）

```bash
dotnet run --project tests/ScenarioOnDrive.Tests/ScenarioOnDrive.Tests.csproj -c Release
```

---

## 導入手順（Windows / BVE5.8・BVE6）

1. 前提として [BveEX](https://bveex.okaoka-depot.com/)（v2.1 系推奨）を BVE に導入します。
2. ビルド出力を BveEX の `Extensions` フォルダに以下のように配置します。
   ```text
   <BVE フォルダ>\Input Devices\BveEx\<バージョン>\Extensions\
   ├── ScenarioOnDrive.Plugin.dll
   └── Helper\
       ├── ScenarioOnDrive.Helper.exe
       └── ScenarioOnDrive.Core.dll
   ```
   ※ `BveEx.PluginHost.dll` / `BveEx.CoreExtensions.dll` は BveEX 本体が読み込むため、`Extensions` フォルダには重複配置しないでください。

---

## Google OAuth セットアップ（BYOC 方式）

Google ドライブの展開済みフォルダを読み取るには `drive.readonly` スコープが必要です。各自の Google Cloud プロジェクトで認証情報を作成します（個人利用なら審査・費用不要）。

1. [Google Cloud Console](https://console.cloud.google.com/) で新しいプロジェクトを作成します。
2. 「API とサービス」→「ライブラリ」から **Google Drive API** を有効化します。
3. 「Google Auth Platform（OAuth 同意画面）」を設定します。
   - **対象（User Type）**: 外部（External）
   - **スコープ**: `https://www.googleapis.com/auth/drive.readonly` を追加
   - **テストユーザー**: 自分の Google アカウントを追加
   - **7 日ごとの再ログインを防ぎたい場合**: 公開ステータスを **「本番環境（In production）」** に変更してください（未審査の警告画面が初回表示されますが、自分専用プロジェクトであれば審査なし・長期リフレッシュトークンで動作します）。
4. 「認証情報」→「認証情報を作成」→「OAuth クライアント ID」→ アプリケーションの種類で **デスクトップ アプリ** を選択します。
5. 発行された JSON ファイル（`credentials.json`）をダウンロードし、PC 上の安全な場所に保存します（Git 等にコミットしないでください）。

---

## 使い方

1. BVE を起動し、右クリックメニューから **`ScenarioOnDrive: ドライブからシナリオを開く...`** を選びます。
2. 初回のみ **「設定」** タブで以下を指定し **「設定を保存」** → **「Google ログイン」** を行います。
   - `credentials.json (BYOC)`
   - `Drive ルートフォルダ URL/ID`（`Scenarios` フォルダ、または `../../` 参照がある場合は 1 つ上の `BveTs` フォルダ）
   - `キャッシュ先`（`MAX_PATH` 260 文字対策のため既定の `C:\BveSoD\c` のような短いパスを推奨）
   - `キャッシュ保持方針`（既定: `プレイ後毎回削除` / 任意で `容量上限まで保持 (LRU)`）
3. **「シナリオ」** タブで **「インデックス更新」** を押します（2 回目以降は `changes.list` による差分更新）。
4. 遊ぶシナリオを選んで **「プレイ（必要分だけ取得）」** をクリックします（共有 URL / ファイル ID の直接指定も可能）。
5. もし ATS プラグイン等が独自ファイル不足で正常に動かない場合は、右クリックメニューの **`ScenarioOnDrive: 現在のシナリオを丸ごと再同期...`**（またはランチャーの丸ごと同期ボタン）を実行してください。「次回用に丸ごと同期ルールを保存」にチェックを入れておけば、プレイ後に実キャッシュを削除しても次回以降は自動で揃います。

---

## 既知の注意点

- **Windows Defender 等**: 毎回 `.dll` をキャッシュへ展開するため、環境によってはスキャン遅延や未知の ATS `.dll` 隔離が発生する場合があります。必要に応じてキャッシュフォルダを除外設定してください。
- **Google ドライブのダウンロードクォータ**: 毎回削除運用で同一の大容量シナリオを短時間に何度も取得すると Google 側の日次制限に当たる場合があります。その際は設定で「容量上限まで保持 (LRU)」に切り替えてください。
- **Windows 実機での確認推奨項目**: [docs/DESIGN.md#10-検証範囲と-windows-実機確認項目](docs/DESIGN.md) を参照してください。

---

## ライセンスと謝辞

- 本プロジェクトは BveEX フレームワーク上で動作します。BveEX 本体は `PolyForm Noncommercial License 1.0.0`（非商用）で提供されています。