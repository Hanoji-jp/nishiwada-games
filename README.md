# Nishiwada Games Launcher

GitHub Releases に上げたゲームを一覧から選んで、インストール・更新・起動できる Windows 用ランチャー。

## 使い方（遊ぶ人）

1. [ダウンロード用リポジトリ](https://github.com/Hanoji-jp/nishiwada-games-launcher) から `NishiwadaLauncher.exe` を落として起動する（インストール不要、.NET も不要）
2. 左の一覧からゲームを選んで「インストール」
3. 「プレイ」で起動。新しい Release が出ていると一覧にオレンジの点が付き、ボタンが「更新する」になる

- ゲームは `%LOCALAPPDATA%\NishiwadaGames\games\<id>\` に入る
- 更新しても、zip に入っていないファイル（ゲームが自分で書いたセーブや設定）は消えずに残る
- アンインストールするとフォルダごと消える（セーブも消える）

## ゲームを上げる（作る人）

ゲームはすべてこのリポジトリ（[Hanoji-jp/nishiwada-games](https://github.com/Hanoji-jp/nishiwada-games)）の
Releases に上げる。ブラウザだけでできる。どのゲームの Release かは**タグの頭**で見分ける。

### 新しいバージョンを出す

1. ゲームのフォルダを zip にする（右クリック →「圧縮先」→「ZIP ファイル」）。中に起動する exe が入っていればよい
2. [Release の作成ページ](https://github.com/Hanoji-jp/nishiwada-games/releases/new) を開く
3. 「Choose a tag」に **`ゲームのid-バージョン`** を打ち、「Create new tag」を押す（例: `mygame-v1.0`）
4. タイトル（例: `My Game v1.0`）と、更新内容を書く。更新内容はランチャーにそのまま出る
5. zip をドラッグして、アップロードが終わるまで待つ（1 ファイル 2GB まで）
6. 「Set as a pre-release」には**チェックを入れない**。「Publish release」を押す

これで、全員のランチャーに「更新する」が出る。

- タグは毎回 `mygame-` で始める。頭が違うと別のゲームの扱いになる
- 「pre-release」や「Draft」のままだとランチャーには出ない

### 新しいゲームを足す（最初の 1 回だけ）

リポジトリ直下の [`games.json`](games.json) を GitHub 上で編集して、`games` に 1 つ足す。
ランチャーは起動時と「再読み込み」でこのファイルを読みに来るので、**exe を配り直す必要はない**
（GitHub 側のキャッシュで反映まで数分かかることがある）。

```json
{
  "id": "mygame",
  "title": "My Game",
  "repo": "Hanoji-jp/nishiwada-games",
  "tagPrefix": "mygame-",
  "description": "ゲームの説明（任意）"
}
```

前のゲームとのあいだに `,` を忘れないこと。

| 項目 | 必須 | 内容 |
|---|---|---|
| `id` | ○ | インストール先のフォルダ名。英数字と `. _ -` だけ。ほかのゲームと重ねない |
| `title` | ○ | 表示名 |
| `repo` | ○ | Release を置くリポジトリ。ふつうは `Hanoji-jp/nishiwada-games` |
| `tagPrefix` | | このゲームのタグの頭（例: `mygame-`）。1 つのリポジトリに何本も置くときは必須 |
| `asset` | | 添付ファイル名。`{tag}` がタグ名、`*` が任意の文字列になる。省略すると zip |
| `exe` | | 起動する exe（ファイル名か zip 内の相対パス）。省略すると自動で探す |
| `color` | | テーマ色（`#RRGGBB`） |
| `description` / `image` | | 説明文とヘッダー画像の URL |

ゲームごとに別の公開リポジトリを使ってもよい。そのときは `repo` をそのリポジトリにして `tagPrefix` は書かない。

GitHub API の回数制限（1 時間 60 回）に当たっても、前回の情報か、API を使わない方法で最新版を落とせる。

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

### ランチャーを配り直す

配布用の exe は、別のリポジトリ [Hanoji-jp/nishiwada-games-launcher](https://github.com/Hanoji-jp/nishiwada-games-launcher) に置いている。
手元では `download\` フォルダがそのリポジトリ（このリポジトリには含めない）。

1. `NishiwadaLauncher.csproj` の `Version` を上げる
2. 上の `dotnet publish` を実行する
3. exe を差し替えて push する

```powershell
Copy-Item publish\NishiwadaLauncher.exe download\
git -C download commit -am "Nishiwada Games Launcher v0.x.x"
git -C download push
```

ダウンロードのリンク（`.../raw/main/NishiwadaLauncher.exe`）は変わらない。
ゲームが増えるだけなら、ランチャーを配り直す必要はない。
