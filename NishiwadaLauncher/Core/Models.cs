namespace NishiwadaLauncher.Core;

/// <summary>games.json の中身。</summary>
public sealed class Catalog
{
    /// <summary>空でなければ、起動時にこの URL からゲーム一覧を取り直す（ランチャーを配り直さずにゲームを追加できる）。</summary>
    public string? RemoteCatalogUrl { get; set; }

    public List<GameEntry> Games { get; set; } = new();
}

/// <summary>ゲーム 1 本分の設定。</summary>
public sealed class GameEntry
{
    /// <summary>インストール先のフォルダ名にも使う。英数字と . _ - のみ。</summary>
    public string Id { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>"owner/repo" 形式。公開リポジトリであること。</summary>
    public string Repo { get; set; } = "";

    /// <summary>
    /// 1 つのリポジトリに複数のゲームの Release を置くとき、このゲームのタグの頭に付く文字（例: "tankace-"）。
    /// 指定すると、このゲームの最新版は「タグがこれで始まる Release のうち一番新しいもの」になる。
    /// </summary>
    public string? TagPrefix { get; set; }

    /// <summary>Release の添付ファイル名。{tag} がタグ名、* が任意の文字列に置き換わる。省略時は最初の .zip。</summary>
    public string? Asset { get; set; }

    /// <summary>起動する exe。zip 内の相対パスかファイル名。省略時は自動で探す。</summary>
    public string? Exe { get; set; }

    public string? Description { get; set; }

    /// <summary>テーマ色（#RRGGBB）。</summary>
    public string? Color { get; set; }

    /// <summary>ヘッダー画像の URL（任意）。</summary>
    public string? Image { get; set; }
}

public sealed record ReleaseInfo(
    string Tag,
    string? Name,
    string? Body,
    DateTimeOffset? PublishedAt,
    string AssetName,
    string DownloadUrl,
    long? Size)
{
    /// <summary>キャッシュを使ったときなどの補足メッセージ。</summary>
    public string? Notice { get; init; }
}

public sealed class InstallRecord
{
    public string Tag { get; set; } = "";
    public string ExeRelativePath { get; set; } = "";
    public DateTimeOffset InstalledAt { get; set; }
}

public sealed record InstallProgress(string Text, double? Percent);

/// <summary>画面にそのまま出してよいエラー。</summary>
public sealed class LauncherException(string message) : Exception(message);
