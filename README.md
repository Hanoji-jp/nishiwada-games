# Nishiwada Games Launcher

GitHub Releases に上げたゲームを一覧から選んで、インストール・更新・起動できる Windows 用ランチャー。

## 使い方（遊ぶ人）

1. `NishiwadaLauncher.exe` を起動する（インストール不要、.NET も不要）
2. 左の一覧からゲームを選んで「インストール」
3. 「プレイ」で起動。新しい Release が出ていると一覧にオレンジの点が付き、ボタンが「更新する」になる

- ゲームは `%LOCALAPPDATA%\NishiwadaGames\games\<id>\` に入る
- 更新しても、zip に入っていないファイル（ゲームが自分で書いたセーブや設定）は消えずに残る
- アンインストールするとフォルダごと消える（セーブも消える）

## ゲームを追加する（作る人）

### 1. Release の出し方

- リポジトリは **公開（Public）** にする。非公開だとランチャーから落とせない
- Release に **zip を 1 つ** 添付する。名前は毎回同じ形にする（例: `DriftProject_0.3.1.zip`）
- zip の中に起動する exe が入っていればよい。フォルダに包まれていても自動で中を見る

### 2. `games.json` に 1 行足す

リポジトリ直下の [`games.json`](games.json) を GitHub 上で編集してコミットするだけでよい。
ランチャーは起動時と「再読み込み」でこのファイルを読みに来るので、**exe を配り直す必要はない**
（GitHub 側のキャッシュで反映まで数分かかることがある）。

```json
{
  "id": "drift-project",
  "title": "DRIFT PROJECT",
  "repo": "Hanoji-jp/DRIFT-PROJECT",
  "asset": "DriftProject_{tag}.zip",
  "exe": "DRIFT PROJECT.exe",
  "color": "#E5533D",
  "description": "ゲームの説明（任意）",
  "image": "https://.../header.png"
}
```

| 項目 | 必須 | 内容 |
|---|---|---|
| `id` | ○ | インストール先のフォルダ名。英数字と `. _ -` だけ |
| `title` | ○ | 表示名 |
| `repo` | ○ | `owner/repo` |
| `asset` | | 添付ファイル名。`{tag}` がタグ名、`*` が任意の文字列になる。省略すると最初の zip |
| `exe` | | 起動する exe（ファイル名か zip 内の相対パス）。省略すると自動で探す |
| `color` | | テーマ色 |
| `description` / `image` | | 説明文とヘッダー画像 |

`asset` に `{tag}` を入れておくと、GitHub API の回数制限（1 時間 60 回）に引っかかったときも
API を使わない方法で最新版を落とせる。

### ゲーム一覧の読み込み順

1. `remoteCatalogUrl`（このリポジトリの `games.json` の raw URL）
2. 1 が取れないとき（オフライン、JSON の書き間違いなど）は、前回取れた一覧
3. それもなければ、exe に組み込んだ `games.json`（ビルドした時点の中身）

JSON を書き間違えても、ランチャーは前回の一覧で動き続ける。ゲームが増えないときは書き方を確かめる。

手元で試すときは、`NishiwadaLauncher.exe` と同じフォルダに `games.json` を置き、
その中の `remoteCatalogUrl` を `""` にするとそちらだけが使われる。

## ビルド

.NET 10 SDK が必要。

```powershell
dotnet build NishiwadaLauncher
```

配布用の exe 1 つにまとめる（.NET が入っていない PC でも動く）:

```powershell
dotnet publish NishiwadaLauncher -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```

`publish\NishiwadaLauncher.exe` を配ればよい。
