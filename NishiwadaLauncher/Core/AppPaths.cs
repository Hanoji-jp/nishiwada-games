using System.Text.Json;

namespace NishiwadaLauncher.Core;

public static class AppPaths
{
    /// <summary>データの置き場所。テスト用に環境変数 NISHIWADA_GAMES_HOME で差し替えられる。</summary>
    public static string Root { get; } =
        Environment.GetEnvironmentVariable("NISHIWADA_GAMES_HOME") is { Length: > 0 } home
            ? Path.GetFullPath(home)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NishiwadaGames");

    public static string Games => Path.Combine(Root, "games");
    public static string Downloads => Path.Combine(Root, "downloads");
    public static string Cache => Path.Combine(Root, "cache");
    public static string InstallsFile => Path.Combine(Root, "installs.json");
    public static string ReleaseCacheFile => Path.Combine(Cache, "releases.json");
    public static string CatalogCacheFile => Path.Combine(Cache, "catalog.json");

    public static string UserAgent { get; } =
        "NishiwadaGamesLauncher/" + (typeof(AppPaths).Assembly.GetName().Version?.ToString(3) ?? "0");

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static bool IsInside(string root, string path)
    {
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>一時ファイルに書いてから置き換える（途中で落ちても壊れないように）。</summary>
    public static void WriteAllTextAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return i == 0 ? $"{bytes} B" : $"{v:0.0} {units[i]}";
    }
}
