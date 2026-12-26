# ScenarioOnDrive

Google ドライブ上にアップロードした展開済み BVE Trainsim（5.8 / 6）シナリオフォルダから、**プレイに必要なファイルだけを自動解析・オンデマンド取得**して遊べる BveEX 拡張機能です。

数十〜100GB 規模のシナリオコレクションを丸ごとローカルに置かなくても、プレイ時に必要分だけ取得し、**プレイ終了後にキャッシュを自動削除**（学習済みの追加同期ルール・メタデータインデックス・ヘッダーキャッシュ・信頼済み DLL ハッシュのみ保持）できます。

詳細な設計・制約・対策は [docs/DESIGN.md](docs/DESIGN.md) を参照してください。

---

## 特長

- **BVE6（x64）/ BVE5.8（x86）両対応**（`AnyCPU` / `.NET Framework 4.8`）
- **外部ヘルパー `.exe` 分離構成**により、`BveTs.exe` 内の依存 DLL 衝突（Assembly Hell）を回避し、終了直後のロックされた `.dll` キャッシュ削除を実現
- **BYOC（Bring Your Own Credentials）＋ OAuth 2.0（PKCE / `drive.readonly`）**で非公開・限定公開フォルダに対応（トークンは Windows DPAPI で暗号化保存）
- **大規模コレクション向けの高速インデックス・BVE 風ブラウザ**
  - 一括メタデータ取得＋gzip 通信＋コンパクトバイナリ `index.bin`＋`changes.list` による差分更新
  - `BveTs Scenario` ヘッダー検証による非シナリオ（`ReadMe` 等）の除外と、路線名・車両名・作者・説明・サムネイルの取得
  - 路線グループ表示・下部詳細ペイン・**「サムネ表示」タイルモード**
- **BVE5/6 参照グラフ自動解析（並列・進捗表示付き）**
  - シナリオ（`|` 区切り重み付き複数候補）、マップ（`include` のルート基準展開・共有 `$var` 変数・`Train.Add`・`BveEx.MapPlugin.Load*`）、ストラクチャ／サウンドリスト
  - テキスト＆バイナリ `.x`（Shift-JIS / CP932 テクスチャ名対応）、`.csv` / `.b3d`（昼夜テクスチャ・`[Texture]` スコープ）
  - 車両（`MotorNoise` / `PerformanceCurve`（`Notch.txt` の `Power`/`Brake` CSV テーブル））、パネル、車両サウンド（スペース含みキー対応）
  - `detailmodules*.txt`、`MapPluginUsing.xml` / `VehiclePluginUsing.xml`（`<車両名>.VehiclePluginUsing.xml` 含む）、`BveEx.RichLoad` XML
  - 文字コード判定（BOM → 末尾カンマ付きヘッダー `:shift_jis,,,` 等 → 厳密 UTF-8 → CP932 フォールバック）
  - Windows 互換のパス吸収（NFC/NFD 揺れ、末尾ドット／スペース除去、ファイル名中の `'` 等）
- **静的解析できないファイルへの対策**
  - 上限ガード付きプラグイン専用サブフォルダ自動同期（`Ats` / `MapPlugins` / `BveExPlugins` / `C-ATS` / `DetailManager` 等）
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
├── .github/workflows/
│   ├── ci.yml                    # Ubuntu テスト + Windows ビルド + PS 構文検査
│   └── release.yml               # v* タグで Release ZIP を自動生成・公開
├── docs/DESIGN.md
├── scripts/
│   ├── install.ps1               # BveEX 2.0\Extensions 自動検出・配置スクリプト
│   └── uninstall.ps1             # アンインストールスクリプト（設定・ルールは保持）
├── src/
│   ├── ScenarioOnDrive.Core/     # netstandard2.0 (NuGet 依存ゼロ)
│   ├── ScenarioOnDrive.Helper/   # net48 WinForms (ランチャー / 認証 / 削除 watchdog)
│   ├── ScenarioOnDrive.Plugin/   # net48 BveEX 拡張機能 (外部依存ゼロ)
│   └── ScenarioOnDrive.Setup/    # net48 WinForms 単一ファイル GUI インストーラー (外部依存ゼロ)
└── tests/
    └── ScenarioOnDrive.Tests/    # net8.0 自己完結テストランナー
```

---

## 導入手順（Windows / BVE5.8・BVE6）

### 1. 前提ソフトウェアの準備

1. [BveEX](https://bveex.okaoka-depot.com/)（v2.1 系推奨）を BVE に導入します。
   - インストーラ（[automatic9045/BveEX.Setup](https://github.com/automatic9045/BveEX.Setup)）で **「BveEX プラグインの開発を予定されていますか?」** と聞かれた場合は、**「SDK をインストールしない」** で問題ありません（本リポジトリをソースからビルドする場合も NuGet パッケージを使用するため BveEX SDK は不要です）。
   - ※ BveEX 公式インストーラーは BveEX 本体専用であり、個別拡張プラグイン用のインストーラー機構は提供されていないため、拡張機能である本プラグインは BveEX 本体が参照する `2.0\Extensions` フォルダに配置します。
2. ソースからビルドする場合のみ、[.NET SDK](https://dotnet.microsoft.com/download)（および `.NET Framework 4.8 Targeting Pack`、または Visual Studio 2022 の「.NET デスクトップ開発」）を用意します。

> **注意（Windows のシェル）**
> スクリプトを使う手順はすべて **PowerShell** で実行してください（WSL 未構成環境では `bash` は動作しません）。

### 2. BveEX の `Extensions` フォルダについて

BveEX 公式インストーラーで導入した場合、BVE5.8 / BVE6 のインストールフォルダ直下ではなく、**`BveEx.Caller.InputDevice.txt` に書かれた共通フォルダ**（既定は **`C:\Users\Public\Documents\BveEx`**）配下の `2.0\Extensions` が使われます。

手動確認する場合（PowerShell）：

```powershell
Get-Content "C:\Program Files\mackoy\BveTs6\Input Devices\BveEx.Caller.InputDevice.txt"
Get-Content "C:\Program Files (x86)\mackoy\BveTs5\Input Devices\BveEx.Caller.InputDevice.txt"
```

> **重要：`Legacy\Extensions` ではなく `2.0\Extensions` に入れてください**
> `C:\Users\Public\Documents\BveEx\` 配下には以下の 2 つが存在することがあります。
> - `2.0\Extensions`（**こちらが正解**。中に `BveEx.CoreExtensions.dll` がある通常版 / BVE5.8・BVE6 共通）
> - `Legacy\Extensions`（**入れない**。中に `AtsEx.CoreExtensions.dll` がある旧互換用）

### 3A. GUI インストーラー（`Setup.exe`）から導入する（推奨）

ビルド環境・ZIP 展開・PowerShell 操作は不要です。

1. GitHub の [Releases](https://github.com/ikumayuki/ScenarioOnDrive/releases) から最新の `ScenarioOnDrive-v*-Setup.exe` をダウンロードして起動します。
   - ※ コード署名がないため、Windows SmartScreen（「Windows によって PC が保護されました」）が表示された場合は **「詳細情報」→「実行」** を選択してください。中身が気になる場合は下の **3B（ZIP 版）** も利用できます。
2. `BveEx.Caller.InputDevice.txt` から `2.0\Extensions` が自動検出されるので、内容を確認して **「インストール / 更新」** をクリックします（アンインストールも同じ画面から実行でき、設定・学習ルールは既定で保持されます）。

### 3B. Release ZIP から導入する

中身を確認してから配置したい場合はこちらを使えます。

1. GitHub の [Releases](https://github.com/ikumayuki/ScenarioOnDrive/releases) から最新の `ScenarioOnDrive-v*.zip` をダウンロードします。
2. ZIP を展開する前に、必要に応じて ZIP ファイルの「プロパティ → **ブロックの解除**」にチェックを入れて適用します（スクリプト実行時に `Unblock-File` も自動実行されます）。
3. 展開したフォルダで PowerShell を開き、同梱の `install.ps1` を実行します（`BveEx.Caller.InputDevice.txt` を読み、`Legacy\Extensions` を避けて `2.0\Extensions` へ自動配置します）。
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install.ps1
   ```
   - 配置先を手動指定したい場合：`-ExtDir "C:\Users\Public\Documents\BveEx\2.0\Extensions"`
   - アンインストールする場合：`powershell -ExecutionPolicy Bypass -File .\uninstall.ps1`（`%LOCALAPPDATA%\ScenarioOnDrive` の設定・学習ルールは残ります）

### 3C. ソースからビルドして配置する

`src\` の直下に DLL はありません。ビルド出力は各プロジェクトの **`bin\Release\net48\`** に生成されます。

| 配置先（`2.0\Extensions\` 基準） | コピー元（リポジトリルート基準） | 備考 |
| :--- | :--- | :--- |
| `ScenarioOnDrive.Plugin.dll` | `src\ScenarioOnDrive.Plugin\bin\Release\net48\ScenarioOnDrive.Plugin.dll` | `.pdb` はデバッグ用なので不要 |
| `Helper\ScenarioOnDrive.Helper.exe` | `src\ScenarioOnDrive.Helper\bin\Release\net48\ScenarioOnDrive.Helper.exe` | 必須 |
| `Helper\ScenarioOnDrive.Core.dll` | `src\ScenarioOnDrive.Helper\bin\Release\net48\ScenarioOnDrive.Core.dll` | 必須 |
| `Helper\ScenarioOnDrive.Helper.exe.config` | `src\ScenarioOnDrive.Helper\bin\Release\net48\ScenarioOnDrive.Helper.exe.config` | 生成されていればコピー |

※ `BveEx.PluginHost.dll` / `BveEx.CoreExtensions.dll` は BveEX 本体が読み込むため、`Extensions` フォルダへ重複配置しないでください。

#### ビルド＆配置（更新時も共通）PowerShell スクリプト

`$repoDir` をご自身の環境に合わせて実行してください（`scripts\install.ps1` を使えば配置先の自動検出と `Unblock-File` も行います）。

```powershell
$ErrorActionPreference = "Stop"

$repoDir = "$env:USERPROFILE\Downloads\ScenarioOnDrive"

# DLL ロック防止のため起動中チェック
if (Get-Process -Name "BveTs", "ScenarioOnDrive.Helper" -ErrorAction SilentlyContinue) {
    throw "BveTs.exe または ScenarioOnDrive.Helper.exe が起動中です。終了してから再実行してください。"
}

Set-Location $repoDir
if (Test-Path ".git") {
    git pull --ff-only origin main
    if ($LASTEXITCODE -ne 0) { throw "git pull 失敗 ($LASTEXITCODE)" }
}

dotnet build ScenarioOnDrive.sln -c Release
if ($LASTEXITCODE -ne 0) { throw "dotnet build 失敗 ($LASTEXITCODE)" }

powershell -ExecutionPolicy Bypass -File "$repoDir\scripts\install.ps1"
```

### 開発者向け：Release 自動生成 / Linux テスト

- **GitHub Releases 自動公開**: `v*` タグを push すると [.github/workflows/release.yml](.github/workflows/release.yml) が Windows 上でビルド・テスト・PowerShell 構文チェック・禁止ファイル検査（`BveEx.*` / `*.pdb` 非混入）を行い、**`ScenarioOnDrive-<tag>-Setup.exe`** と **`ScenarioOnDrive-<tag>.zip`**（および各 `.sha256`）を Releases に自動添付します。
  ```bash
  git tag v0.1.0
  git push origin v0.1.0
  ```
  ※ Actions タブの `Release` → `Run workflow` からは Release を作らず Artifact の生成テストだけ実行できます。
- **Linux（Core + 自動テストのみ）**:
  ```bash
  dotnet run --project tests/ScenarioOnDrive.Tests/ScenarioOnDrive.Tests.csproj -c Release
  ```

---

## Google OAuth セットアップ（BYOC 方式）

### なぜ「リンクを知っている全員」＋ API キー（ログイン不要）方式を使わないのか

Google Drive API v3 において、API キーは **「どの Google Cloud プロジェクトからの通信か」を示すだけで、「誰の Google ドライブか」を示しません（本人確認がない）**。そのため、「リンクを知っている全員が閲覧可」のフォルダに API キーだけでアクセスすると、以下の公式仕様上の制限が発生します。

1. **初回スキャンが非常に遅くなる**: `q=trashed = false` によるマイドライブ全体の一括取得（1 ページ 1,000 件）が使えず、`'<フォルダID>' in parents and trashed = false` で **フォルダを 1 つずつ再帰取得**するしかありません（Drive API に再帰検索演算子は無く、約 1.8 万フォルダ規模だと最低 1.8 万回超の通信になります）。
2. **`changes.list`（差分更新）が使えない**: [changes.list](https://developers.google.com/workspace/drive/api/reference/rest/v3/changes/list) は「特定ユーザーのドライブの変更履歴」を返す API で OAuth スコープ必須のため、更新確認のたびにフル再帰スキャンが必要になります。
3. **`fullText contains`（サブフォルダ全文検索）が動かない**: 対象ユーザーのドライブが存在しないため、`BveTs Scenario` の横断検索が利用できません。
4. **誤検知ブロック解除（`acknowledgeAbuse=true`）が効かない**: `.dll` 等が誤ってマルウェア扱い（`cannotDownloadAbusiveFile`）された際にリスク承知で取得する機能は、公式仕様上 **ファイル所有者または共有ドライブ管理者本人のみ** に制限されています。
5. **API キーも配布ソフトに埋め込めない**: クォータ枯渇・悪用を防ぐため、結局各自で Google Cloud プロジェクト作成と Drive API 有効化が必要になります。

最初の 1 回だけ OAuth 2.0（`drive.readonly`）を設定すれば、非公開のまま **高速一括スキャン・差分更新・全文検索・誤検知解除** がすべて利用できます（個人利用なら審査・費用不要）。

> 個人で集めた BVE アドオンは再配布禁止のものも多いため、意図しない URL 流出防止の観点からも非公開フォルダ＋ OAuth 2.0 運用をおすすめします。

### 設定手順

1. [Google Cloud Console](https://console.cloud.google.com/) で新しいプロジェクトを作成します。
2. **「API とサービス」→「ライブラリ」** から **Google Drive API** を検索して **有効化** します。
3. **「Google Auth Platform」**（旧「OAuth 同意画面」）を開き、以下を設定します。
   - **ブランディング**:
     - **アプリ名**（例: `ScenarioOnDrive`）
     - **ユーザーサポートメール**（自分の Gmail アカウント）
     - 画面下部の **デベロッパーの連絡先情報**（自分のメールアドレス）
     - ※ **「アプリのロゴ」や「アプリのドメイン」は個人利用なら空欄のままにしてください**（ロゴを設定すると確認送信が必要になるため、空欄推奨です）。
     - 入力後に **保存** します。
   - **対象**:
     - User Type は **外部（External）** を選択します。
     - **7 日ごとの再ログインを防ぎたい場合**は、公開ステータスで **「アプリを公開」** を押して **本番環境（In production）** にします（未確認アプリの警告画面が初回ログイン時に出ますが、「詳細」→「（アプリ名）に移動」で続行でき、審査なし・長期リフレッシュトークンで動作します）。
     - ※ 「アプリを公開」ボタンがグレーアウトし *「アプリを公開するには、[ブランディング] ページで構成を完了する必要があります。」* と表示される場合は、上記の「ブランディング」必須項目（アプリ名・サポートメール・デベロッパー連絡先）が保存されているか確認してください。
     - 「テスト中」のまま運用する場合は、**テストユーザー** に自分の Google アカウントを追加してください（ただしリフレッシュトークンは 7 日で失効します）。
   - **データアクセス（スコープ）**:
     - 作成ウィザード上で *「スコープ（省略可）」* と表示される場合がありますが、本アプリでは **必須** です。
     - **「スコープを追加または削除」** を開き、`https://www.googleapis.com/auth/drive.readonly` を追加（一覧で見つからない場合は下部の手動追加欄に貼り付け）→「更新」→「保存」します。
4. **「クライアント」→「+ クライアントを作成」**（または「認証情報」→「認証情報を作成」→「OAuth クライアント ID」）で、アプリケーションの種類に **デスクトップ アプリ** を選択して作成します。
5. JSON ファイルをダウンロードします。
   - 作成直後のダイアログ、または「クライアント」一覧の **編集（鉛筆アイコン）** → **「JSON をダウンロード」** から取得できます。
   - ファイル名は **`client_secret_....apps.googleusercontent.com.json`** のような長い名前になりますが、**`credentials.json` へリネームする必要はありません**。そのまま安全な場所に保存してください（Git 等にコミットしないでください）。

---

## 使い方

1. BVE を起動し、画面を右クリックして **`ScenarioOnDrive: ドライブからシナリオを開く...`** を選びます。
   - 導入に成功していれば、`BveEX バージョン情報・プラグイン一覧...` の下に以下 2 項目が表示されます。
     - `ScenarioOnDrive: ドライブからシナリオを開く...`
     - `ScenarioOnDrive: 現在のシナリオを丸ごと再同期...`
2. 初回のみ **「設定」** タブで以下を指定し、**「設定を保存」** → **「Google ログイン」** を行います。
   - `credentials.json (BYOC)`: 手順 5 でダウンロードした `client_secret_...json` を「参照...」で選択
   - `Drive ルートフォルダ URL/ID`: 展開済みシナリオを置いた Google ドライブのフォルダ URL または ID
   - `ルート階層の解釈`: `Scenarios フォルダ自体を指定`（`../../` で 1 つ上の共通フォルダを参照する場合は `1つ上 (BveTs 等) を指定`）
   - `キャッシュ先 (短いパス推奨)`: 既定の `C:\BveSoD\c`（`MAX_PATH` 260 文字対策）
   - `キャッシュ保持方針`: 既定は `プレイ後毎回削除（推奨）`（任意で `容量上限まで保持 (LRU)`）
3. **「シナリオ」** タブで **「インデックス更新」** を押します。
   - 初回は全メタデータを一括取得してバイナリ `index.bin` に保存します。2 回目以降は差分更新です（構成を大きく変えた場合のみ **「全体再スキャン」** にチェックを入れて更新）。
   - ※ `desktop.ini` はクラウド側に無くても正常です。
4. **「ヘッダー検証」** を押します。
   - 検証前は `ReadMe` 等の非シナリオ `.txt` が混ざって表示されることがあります。**「ヘッダー検証」** を実行すると、各 `.txt` の先頭から `BveTs Scenario` ヘッダーと路線名・車両名・作者・説明・サムネイル情報を読み込み、一覧表示が **`検証済みシナリオのみ`** に自動で切り替わります。
   - 通常の BVE 構成（シナリオ `.txt` がルート直下にある構成）なら、確認ダイアログの「サブフォルダ内のシナリオも検索しますか？」は **「いいえ」** で完了します。
   - 途中キャンセルしても検証済み分は `scenario-headers.json` に保存され、次回は未検証分だけ続行できます。
5. 表示を切り替えてシナリオを選び、**「プレイ（必要分だけ取得）」**（またはダブルクリック）をクリックします。
   - 上部の **「表示」** コンボボックス：`ルート直下 (BVE標準)` / `検証済みシナリオのみ` / `候補 (サブフォルダ含む)` / `全 .txt 表示`
   - 上部の **「サムネ表示」** ボタン：BVE 本体と同じタイル表示（サムネイル＋タイトル＋路線名＋車両名＋作者）に切り替えられます。
   - 共有 URL / ファイル ID を直接入力して **「直接開く」** こともできます。
   - 依存関係解析中は、ステータスバーに完了件数・発見件数・必要候補数・経過時間がライブ表示されます。
6. もし ATS プラグイン等が独自ファイル不足で正常に動かない場合は、右クリックメニューの **`ScenarioOnDrive: 現在のシナリオを丸ごと再同期...`**（またはランチャー下部の **「車両フォルダ丸ごと同期して開く」** / **「路線フォルダ丸ごと同期して開く」**）を実行してください。**「次回用に丸ごと同期ルールを保存」** にチェックを入れておけば、プレイ後に実キャッシュを削除しても次回以降は自動で揃います。

---

## 既知の注意点・トラブルシューティング

- **右クリックメニューに `ScenarioOnDrive` が表示されない / `Initialization failed`**
  - 配置先が `Legacy\Extensions` ではなく **`2.0\Extensions`** か確認してください。
  - ログは `%LOCALAPPDATA%\ScenarioOnDrive\logs\plugin.log` および `helper.log` に出力されます。
- **`ScenarioOnDrive.Helper.exe` が見つからないと表示される**
  - `2.0\Extensions\Helper\` 直下に `ScenarioOnDrive.Helper.exe` と `ScenarioOnDrive.Core.dll` の両方が揃っているか確認してください。
- **静的解析できないファイル（圧縮 `.x` / コンパイル済み DLL 内パス）**
  - 圧縮 DirectX モデル（`bzip` / `tzip`）内のテクスチャ参照や、ATS/BveEX DLL にハードコードされた独自ファイルパスは静的解析できません。不足警告が出た場合や動作しない場合は **「丸ごと再同期」＋「次回用に丸ごと同期ルールを保存」** を利用してください（保存済みルールは「診断・学習ルール」タブで確認・削除できます）。
- **Windows Defender 等**
  - 毎回 `.dll` をキャッシュへ展開するため、環境によってはスキャン遅延や未知の ATS `.dll` 隔離が発生する場合があります。必要に応じてキャッシュフォルダ（既定 `C:\BveSoD\c`）を除外設定してください。
- **Google ドライブのレート制限・ダウンロードクォータ**
  - 毎回削除運用で同一の大容量シナリオを短時間に何度も取得すると、Google 側の日次ダウンロード制限や一時的な HTTP 403 レート制限に当たる場合があります。その際は少し時間を置くか、設定で **「容量上限まで保持 (LRU)」** に切り替えてください。
- **Windows 実機での確認推奨項目**: [docs/DESIGN.md#10-検証範囲と-windows-実機確認項目](docs/DESIGN.md) を参照してください。

---

## ライセンスと謝辞

- 本プロジェクトは BveEX フレームワーク上で動作します。BveEX 本体は `PolyForm Noncommercial License 1.0.0`（非商用）で提供されています。