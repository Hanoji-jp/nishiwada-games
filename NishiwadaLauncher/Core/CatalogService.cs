using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NishiwadaLauncher.Core;

public static partial class CatalogService
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoPattern();

    /// <summary>
    /// ゲーム一覧を読む。優先順位:
    /// 1. remoteCatalogUrl（設定されていれば。取れなければ前回のキャッシュ）
    /// 2. exe と同じフォルダの games.json
    /// 3. exe に組み込んだ games.json
    /// </summary>
    public static async Task<(Catalog Catalog, string Source)> LoadAsync(HttpClient http, CancellationToken ct)
    {
        Catalog local;
        string source;
        var sideFile = Path.Combine(AppContext.BaseDirectory, "games.json");
        if (File.Exists(sideFile))
        {
            local = Parse(await File.ReadAllTextAsync(sideFile, ct));
            source = "exe の横の games.json";
        }
        else
        {
            local = Parse(ReadEmbedded());
            source = "組み込みのゲーム一覧";
        }

        if (!string.IsNullOrWhiteSpace(local.RemoteCatalogUrl))
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(15));
                var json = await http.GetStringAsync(local.RemoteCatalogUrl, cts.Token);
                var remote = Parse(json);
                AppPaths.WriteAllTextAtomic(AppPaths.CatalogCacheFile, json);
                return (remote, "オンラインのゲーム一覧");
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                if (File.Exists(AppPaths.CatalogCacheFile))
                {
                    try
                    {
                        return (Parse(await File.ReadAllTextAsync(AppPaths.CatalogCacheFile, ct)), "前回取得したゲーム一覧");
                    }
                    catch (Exception)
                    {
                        // キャッシュが壊れていたら手元の一覧を使う
                    }
                }
            }
        }

        return (local, source);
    }

    public static Catalog Parse(string json)
    {
        Catalog catalog;
        try
        {
            catalog = JsonSerializer.Deserialize<Catalog>(json, AppPaths.Json) ?? new Catalog();
        }
        catch (JsonException ex)
        {
            throw new LauncherException($"games.json の書き方が正しくありません（{ex.LineNumber + 1} 行目付近）。");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        catalog.Games = catalog.Games
            .Where(g => g is not null
                        && IdPattern().IsMatch(g.Id ?? "")
                        && RepoPattern().IsMatch(g.Repo ?? "")
                        && seen.Add(g.Id!))
            .Select(g =>
            {
                if (string.IsNullOrWhiteSpace(g.Title)) g.Title = g.Id;
                return g;
            })
            .ToList();
        return catalog;
    }

    private static string ReadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("games.json")
                           ?? throw new LauncherException("組み込みのゲーム一覧が見つかりません。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
