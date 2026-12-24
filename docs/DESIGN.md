# ScenarioOnDrive 詳細設計書

Google ドライブ上にアップロードされた展開済み BVE Trainsim（5.8 / 6）シナリオフォルダ（数十〜約 100GB 規模を想定）から、プレイに必要なファイルだけを自動解析・オンデマンド取得し、BveEX 拡張機能経由で起動するための設計書です。

---

## 1. 要件まとめ

| 項目 | 決定事項 |
| :--- | :--- |
| 対象 BVE | BVE Trainsim 5.8（32bit）/ 6（64bit）両対応 |
| 配布形態 | GitHub 一般公開（オープンソース） |
| 認証方式 | BYOC（Bring Your Own Credentials）＋ OAuth 2.0（PKCE / `drive.readonly`） |
| Drive データ形式 | 展開済みフォルダ（約 99GB 想定）＋参照グラフ解析による必要分だけ取得 |
| プラグイン種別 | BveEX 拡張機能（`PluginType.Extension`）＋ 外部ヘルパープロセス分離 |
| キャッシュ方針 | **既定はプレイ後毎回削除**（設定で容量上限付き LRU 保持も切替可） |
| 永続化するデータ | Drive メタデータインデックス、学習済み追加同期ルール、信頼済み DLL ハッシュ、最終プレイ履歴（更新検知用） |
| セキュリティ | `.dll` / `.exe` 等を検出した場合、展開・起動前に確認ダイアログ。ハッシュ変更時は信頼済みでも再警告 |
| 起動・操作導線 | 右クリックメニューから一覧ランチャー起動、URL/ID 直接指定、更新通知、不足時の車両/路線フォルダ丸ごと同期＋学習、読込失敗時のリカバリー導線 |
| 既存アップデータ | BveEX `UpdateChecker` 等の通知ダイアログ型はそのまま動作（Drive 側を更新→次回起動で最新版取得） |

---

## 2. なぜ外部ヘルパー `.exe` 分離構成にするか

単一 DLL 構成ではなく、**超軽量 BveEX 拡張 DLL** と **外部ヘルパープロセス（`ScenarioOnDrive.Helper.exe`）** に分離します。

```mermaid
flowchart LR
    subgraph BVE["BveTs.exe (BVE5.8 x86 / BVE6 x64)"]
        Host["BveEX 本体"]
        Plugin["ScenarioOnDrive.Plugin.dll\n(超軽量・外部依存ゼロ)"]
        Host --> Plugin
    end

    subgraph Helper["ScenarioOnDrive.Helper.exe (独立プロセス)"]
        UI["WinForms ランチャー / 設定 / 警告 UI"]
        Core["ScenarioOnDrive.Core.dll\n(純 BCL・NuGet 依存ゼロ)"]
        UI --> Core
    end

    subgraph Local["ローカルストレージ"]
        Meta["%LOCALAPPDATA%\\ScenarioOnDrive\\\nindex / rules / trust / history / token(DPAPI)"]
        Cache["C:\\BveSoD\\c\\<PID>_<id>\\\n(セッション一時キャッシュ)"]
    end

    Drive["Google Drive API v3\n(OAuth 2.0 PKCE + drive.readonly)"]

    Plugin -->|"起動 / CLI引数 / JSON結果ファイル"| Helper
    Core --> Drive
    Core --> Meta
    Core --> Cache
    Plugin -->|"MainForm.OpenScenario (UIスレッド)"| Cache
    Plugin -.->|"BVE 終了時 --cleanup-after-pid"| Helper
```

### メリット

1. **依存 DLL 衝突（Assembly Hell）の完全回避**
   - `BveTs.exe` に読み込まれる `ScenarioOnDrive.Plugin.dll` は `BveEx.PluginHost` / `BveEx.CoreExtensions` と .NET Framework 標準ライブラリしか参照しません（`Newtonsoft.Json` や Google SDK のバージョン衝突が起きません）。
2. **ロックされた ATS / BveEX `.dll` の確実な事後削除**
   - BVE のプロセスが生きている間に `LoadLibrary` された DLL は終了直後まで削除できません。終了時に `Helper.exe --cleanup-after-pid <PID>` が裏で待機し、`BveTs.exe` 終了直後にセッションフォルダを確実に削除します。
3. **UI フリーズの防止**
   - 99GB のインデックス構築や数千ファイルの並列ダウンロードを別プロセスで動かすため、`BveTs.exe` の描画・メッセージループを止めません。
4. **コードのテスタビリティ**
   - 全コアロジック（文字コード判定、パス正規化、参照解析、インデックス、キャッシュ、ルール、信頼管理、OAuth/Drive API クライアント）を NuGet 依存ゼロの `ScenarioOnDrive.Core`（`netstandard2.0`）に集約しているため、Linux 上でも `dotnet` でビルド・自動テスト可能です。

---

## 3. 認証とスコープ設計

### 3.1 `drive.file` + Google Picker を使わない理由

- Google Picker でフォルダを選択（`setSelectFolderEnabled(true)`）しても、`drive.file` スコープの権限は **フォルダ ID 単体**にしか付与されません。子ファイルは `files.list` で返らず、`files.get` も 404 になります。
- 展開済み 99GB フォルダを扱うには `https://www.googleapis.com/auth/drive.readonly` が必須です。

### 3.2 BYOC 方式（GitHub 一般公開との両立）

- プラグインに作者の OAuth クライアント ID を埋め込むと、未審査アプリのユーザー上限（100 人）や審査・監査負担が発生します。
- 各ユーザー自身が Google Cloud Console で作成した「デスクトップアプリ」用 OAuth クライアント JSON（`credentials.json`）を指定して使います。
- **7 日失効の回避**: README のセットアップ手順に、OAuth 同意画面の公開ステータスを **「本番環境（In production）」** にして再同意する手順を明記します（自分 1 人利用の BYOC プロジェクトなら審査不要・警告画面は初回 1 回のみで長期リフレッシュトークンが維持されます）。
- **セキュリティ対策**:
  - Authorization Code + **PKCE（S256）**＋ループバック `HttpListener`（`http://127.0.0.1:<空きポート>/`）を使用。
  - トークンが既にある場合は `prompt=consent` を付けず再利用（発行上限 50/100 個の浪費を防止）。
  - 保存時は Windows **DPAPI（`ProtectedData` / `CurrentUser`）** で暗号化。
  - `invalid_grant` 検知時は `OAuthReauthRequiredException` を投げ、ワンクリックで再認証を案内。

---

## 4. Google Drive API v3 設計

Google 公式 SDK は使用せず、**`HttpClient` + `DataContractJsonSerializer`（純 BCL）** で軽量に実装します。

| 課題 | 実装方針 |
| :--- | :--- |
| 共有ドライブ | 全リクエストに `supportsAllDrives=true&includeItemsFromAllDrives=true` を付与 |
| ゴミ箱混入 | `trashed = false` を全クエリに付与 |
| ショートカット | `application/vnd.google-apps.shortcut` を検出し `shortcutDetails.targetId` を再帰解決（循環参照防止あり） |
| 同名ファイル重複 | 同一親フォルダ内の同名項目は `modifiedTime` が新しい方を採用し、`IsDuplicateWarning` を記録 |
| 初回スキャン負荷 | `pageSize=1000`・`fields` 最小化・非同期・進捗表示・キャンセル対応 |
| 差分インデックス更新 | `changes.getStartPageToken` / `changes.list` で更新・削除・移動のみ反映 |
| 429 / 5xx / 切断 | 並列数制限（既定 6、`SemaphoreSlim`）＋指数バックオフ＆ジッターリトライ |
| 大容量誤検知ブロック | `cannotDownloadAbusiveFile` を検知し `AbusiveFileBlockedException` を通知。所有者ファイルなら明示確認後に `acknowledgeAbuse=true` で再試行可 |
| 日次クォータ上限 | `downloadQuotaExceeded` を検知し、LRU 保持モードへの切替を案内 |
| URL / ID 直接指定 | フォルダ URL・ファイル URL・`open?id=...`・生 ID を正規化して抽出 |

---

## 5. 仮想インデックスと BVE 参照グラフ解析

### 5.1 文字コード 3 段判定（`BveEncodingDetector`）

1. **BOM 判定**（UTF-8 BOM / UTF-16 LE / UTF-16 BE）
2. **BVE 1 行目ヘッダー判定**（例: `BveTs Scenario 2.00:shift_jis` / `:utf-8` / `:utf-16` / `:euc-jp`）
3. **厳密 UTF-8 デコード → 失敗時 CP932（Shift-JIS）フォールバック**

### 5.2 パス正規化と安全性（`BvePathNormalizer`）

- `/` → `\` 統一、重複区切り整理、`.` / `..` 解決。
- 検索は常に `StringComparer.OrdinalIgnoreCase`。
- 絶対パス（`C:\...`）・UNC パス（`\\...`）・ルート外への `..` 脱出を **拒否** し、`UnresolvedReferences` に記録。
- `../../` で `Scenarios` 階層外（例: 共通アセットフォルダ）を参照する構成向けに、設定で Drive ルートを `Scenarios` の 1 つ上（`BveTs` 等）に指定可能。
- 展開予定の全パスに対し、Windows `MAX_PATH` 警告（240 文字以上 / 260 文字超過）を事前チェック。

### 5.3 解析対象ファイルと構文

| ファイル種別 | 主な抽出対象 |
| :--- | :--- |
| Scenario（`.txt`） | `Route`、`Vehicle`（複数行対応）、`Image` |
| Map（`.txt` / `.csv`） | `include`（再帰・循環防止）、`$var = '...'` 単純変数・文字列連結、`Structure.Load`、`Sound.Load`、`Sound3D.Load`、`Station.Load`、`Signal.Load`、`Beacon.Load`、`Train.Add` / `Train[...].Load`、`Background.Change`、`BveEx.MapPlugin.Load` / `LoadAssembly` |
| StructureList（`.txt` / `.csv`） | `.x`、`.csv`、`.b3d` モデルパス |
| `.x` モデル | `xof ... txt` は `TextureFilename { "..." }` 抽出。バイナリ `.x`（`bin` / `bzip`）は画像拡張子トークン走査＋親フォルダフォールバック警告 |
| `.csv` / `.b3d` モデル | `LoadTexture`、`SetTexture`、`Load` |
| SoundList / Sound3DList | `.wav`、`.ogg`、`.mp3`、`.flac` 等 |
| Vehicle（`.txt`） | `PerformanceCurve`、`Parameters`、`Panel`、`Sound`、`Ats`、`Ats32`、`Ats64`（BVE の 32/64bit に応じた優先選択または両取得）、隣接 `VehiclePluginUsing.xml` 自動探索 |
| Panel（`.txt` / `.cfg`） | `Image` / `DaytimeImage` / `NighttimeImage` / `Background` 等の画像参照 |
| Vehicle Sound（`.txt` / `.cfg`） | `= <音声パス>` の音声参照 |
| `MapPluginUsing.xml` / `VehiclePluginUsing.xml` | XML（DTD 禁止）から `Path` 属性・要素の `.dll` を抽出 |
| `detailmodules.txt` / `detailmodulesx64.txt` | 記載された子 `.dll` パスを再帰追跡 |
| `BveEx.RichLoad` 規約 | `Scenarios\BveEx.RichLoad\<シナリオ名>.xml` を自動検出＋内部画像参照を追跡 |

### 5.4 静的解析できないファイルへの 3 層対策

1. **規約パース＋上限付きプラグイン親フォルダ同期**
   - `.dll` が `Ats` / `Ats32` / `Ats64` / `Plugins` / `BveExPlugins` / `MapPlugins` / `DetailManager` 等の専用サブフォルダ内にあり、かつ **ファイル数 ≤ 500 件 ＆ 合計サイズ ≤ 256 MiB**（設定変更可）なら、そのフォルダ配下を丸ごと同期。
   - ルート直下や上限超過フォルダに `.dll` がある場合は暴発防止のため `.dll` 本体＋設定系拡張子（`.txt` / `.ini` / `.xml` / `.json` / `.nut` / `.cfg`）のみ取得し、警告ログを出す。
2. **学習済み追加同期ルール（`rules.json`）**
   - プレイ後に実ファイルキャッシュを毎回削除しても、数 KB のルール（例: 「このシナリオ／車両フォルダでは `車両\Notch` も追加」「車両フォルダ丸ごと同期」）は永続化するため、**2 回目以降は最初から不足なくダウンロード**される。
3. **手動フォールバック＋読込失敗リカバリー導線**
   - ランチャーおよび BVE 右クリックメニューから「車両フォルダ丸ごと同期」「路線フォルダ丸ごと同期」を実行し、次回用にルール保存可能。

---

## 6. キャッシュとセッション管理

- **既定キャッシュ先**: `C:\BveSoD\c\`（`MAX_PATH` 対策で短いパス。設定で変更可）
- **セッション分離**: `<cacheRoot>\<PID>_<8桁HEX>\`
  - 内部に `session.lock`（PID・開始時刻）を配置。BVE5 と BVE6 を同時起動していても、他プロセスのアクティブキャッシュは削除しない。
- **原子ダウンロード**: `.part` 一時ファイルへ書き込み完了後にリネーム。中断・エラー時は残骸を掃除。
- **空き容量チェック**: ダウンロード開始前に `DriveInfo.AvailableFreeSpace` と予定合計サイズ（＋マージン）を比較。
- **削除フロー（`DeleteAfterPlay` 既定）**:
  1. 別シナリオ切替時に前セッションを削除（ロック中の DLL は `pending-delete.json` に記録）。
  2. BVE 終了時（`Dispose`）に `Helper.exe --cleanup-after-pid <PID>` を起動し、`BveTs.exe` 終了直後にセッションディレクトリを丸ごと削除。
  3. 次回 BVE 起動時にも死んだ PID の残存セッションと `pending-delete.json` を掃除。
- **保持モード（任意切替）**: `KeepUpToMaxBytes` を選ぶと上限 GB 内で LRU 保持。

---

## 7. セキュリティ設計

- ダウンロード予定リストに含まれる実行可能拡張子（`.dll`, `.exe`, `.ocx`, `.bat`, `.cmd`, `.ps1`, `.vbs`）を全件抽出。
- `trust.json` の信頼済みハッシュと照合し、各ファイルを `Trusted` / `New` / `Modified` に分類。
  - **過去に信頼したパスでもハッシュが変わっていれば `Modified` として必ず再警告**。
- 確認ダイアログの選択肢：
  - 「今回だけ許可して開く」
  - 「今回のハッシュを信頼済みにして許可」
  - 「キャンセル」
- Windows 保存時に `Zone.Identifier` 代替データストリーム（Mark of the Web）が付いていれば除去。
- XML 解析時は `DtdProcessing.Prohibit`・`XmlResolver = null` で XXE を防止。
- パストラバーサルを正規化層で完全遮断。
- Windows Defender 等による誤検知・隔離時は自動回避不可のため、エラー文面と README に除外案内を記載。

---

## 8. プラグイン ⇔ ヘルパー IPC プロトコル

ファイルベースのシンプルな JSON 応答プロトコル（`%LOCALAPPDATA%\ScenarioOnDrive\ipc\<sessionId>-result.json`）を採用し、パイプのデッドロックやエンコーディング事故を避けます。

1. `ScenarioOnDrive.Plugin` が Helper を起動：
   `ScenarioOnDrive.Helper.exe --gui --owner-pid <PID> --session-id <SESSION_ID> --is64 <true|false> --result-file <PATH>`
   （再同期時は `--resync-scenario-id <ID> --resync-mode <vehicle|route>` を追加）
2. Helper がダウンロード・警告確認・ルール保存を完了したら `HelperResultMessage` JSON を原子書き込みして終了。
   ```json
   {
     "status": "openScenario",
     "scenarioLocalPath": "C:\\BveSoD\\c\\12345_a1b2c3d4\\Scenarios\\Line\\Run.txt",
     "scenarioDriveFileId": "1abc...",
     "scenarioDrivePath": "Scenarios\\Line\\Run.txt",
     "vehicleFolderPaths": ["Scenarios\\Train\\E233"],
     "routeFolderPath": "Scenarios\\Line"
   }
   ```
3. Plugin のバックグラウンド監視がファイルを読み取り、`BveHacker.MainFormSource.BeginInvoke(...)` で **UI スレッド上から** `MainForm.OpenScenario` を呼び出す（`Tick` メソッド内からは絶対に呼ばない）。

---

## 9. プロジェクト構成

```text
ScenarioOnDrive/
├── ScenarioOnDrive.sln
├── Directory.Build.props
├── docs/
│   └── DESIGN.md                     # 本設計書
├── src/
│   ├── ScenarioOnDrive.Core/         # netstandard2.0 (NuGet 依存ゼロ)
│   │   ├── Text/                     # 3段文字コード判定
│   │   ├── Paths/                    # パス正規化・トラバーサル防御・MAX_PATH
│   │   ├── Index/                    # 仮想 Drive インデックス・重複/ショートカット解決
│   │   ├── Parser/                   # BVE5/6 構文パーサー・依存グラフ解決
│   │   ├── Drive/                    # OAuth2 PKCE + Drive API v3 HttpClient
│   │   ├── Security/                 # DLL 検査・信頼ストア
│   │   ├── Cache/                    # セッション管理・PID ロック・LRU・pending-delete
│   │   ├── Storage/                  # 設定・学習ルール・プレイ履歴・JSON 永続化
│   │   ├── Sync/                     # エンドツーエンド同期オーケストレーター
│   │   ├── Ipc/                      # Plugin ↔ Helper プロトコル & CLI ディスパッチャー
│   │   └── Logging/                  # ファイルロガー
│   ├── ScenarioOnDrive.Helper/       # net48 WinForms (DPAPI・Zone.Identifier・GUI・Watchdog)
│   └── ScenarioOnDrive.Plugin/       # net48 BveEX Extension (超軽量・外部依存ゼロ)
└── tests/
    └── ScenarioOnDrive.Tests/        # net8.0 自己完結テストランナー (依存ゼロ)
```

---

## 10. 検証範囲と Windows 実機確認項目

- **Linux 環境で自動検証済み**:
  - `ScenarioOnDrive.Core` のビルド（`netstandard2.0`）
  - `ScenarioOnDrive.Tests` によるユニット／結合テスト（文字コード判定、パス正規化/トラバーサル/`MAX_PATH`、Drive 重複/ショートカット/循環参照、BVE5/6 全参照構文＋変数＋コメント＋バイナリ `.x`＋`detailmodules*.txt`＋`MapPluginUsing.xml`＋`VehiclePluginUsing.xml`＋`RichLoad`、プラグインフォルダ上限ガード、学習ルール永続化、DLL 新規/変更/信頼判定、セッション隔離・ロックファイル・LRU・`pending-delete`、OAuth PKCE/モック Drive API リトライ・`cannotDownloadAbusiveFile`・`changes.list`・URL/ID 抽出、エンドツーエンド同期）
- **Windows 実機で確認が必要な項目**:
  1. Visual Studio 2022 / MSBuild（.NET Framework 4.8 Targeting Pack）での `ScenarioOnDrive.Helper` と `ScenarioOnDrive.Plugin` のビルド（NuGet: `BveEx.PluginHost 2.1.0` / `BveEx.CoreExtensions 2.0.8`）
  2. BVE5.8（32bit）および BVE6（64bit）の両方での BveEX 拡張読み込み・起動直後（`Scenario == null`）の右クリックメニュー動作
  3. `MainForm.OpenScenario` の実機呼び出し確認（BveEX v2.0 / v2.1 のメソッドシグネチャ互換）
  4. `RichLoad` / `UpdateChecker` 導入済み路線（中央西線など）での動作と `Zone.Identifier` 除去確認
  5. BVE 終了直後の `--cleanup-after-pid` によるロック解除・キャッシュ完全削除確認
  6. BVE5 + BVE6 同時起動時のセッション隔離確認
  7. 実 Google アカウントでの BYOC OAuth 同意・トークン更新・99GB フォルダ初回スキャン時間と `changes.list` 差分反映
