using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NishiwadaLauncher.Core;

/// <summary>GitHub Releases から最新版の情報を取る。</summary>
public sealed class GitHubService
{
    /// <summary>この時間内に取った情報は、再読み込みを押さない限りそのまま使う（API の回数制限対策）。</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;
    private readonly HttpClient _noRedirect;
    private readonly object _lock = new();
    private readonly Dictionary<string, CachedRelease> _cache;

    public sealed class CachedRelease
    {
        public string? ETag { get; set; }
        public string Json { get; set; } = "";
        public DateTimeOffset FetchedAt { get; set; }
    }

    private sealed record Asset(string Name, string Url, long Size);

    public GitHubService(HttpClient http)
    {
        _http = http;
        _noRedirect = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        _noRedirect.DefaultRequestHeaders.UserAgent.ParseAdd(AppPaths.UserAgent);
        _cache = LoadCache();
    }

    public async Task<ReleaseInfo> GetLatestAsync(GameEntry game, bool force, CancellationToken ct)
    {
        CachedRelease? cached;
        lock (_lock) _cache.TryGetValue(game.Repo, out cached);

        if (!force && cached is not null && DateTimeOffset.Now - cached.FetchedAt < FreshFor)
            return ParseRelease(cached.Json, game);

        string failure;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{game.Repo}/releases/latest");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            if (cached?.ETag is { } etag)
                req.Headers.TryAddWithoutValidation("If-None-Match", etag);

            using var resp = await _http.SendAsync(req, cts.Token);

            if (resp.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                Store(game.Repo, new CachedRelease { ETag = cached.ETag, Json = cached.Json, FetchedAt = DateTimeOffset.Now });
                return ParseRelease(cached.Json, game);
            }

            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                var info = ParseRelease(json, game);
                Store(game.Repo, new CachedRelease { ETag = resp.Headers.ETag?.ToString(), Json = json, FetchedAt = DateTimeOffset.Now });
                return info;
            }

            if (resp.StatusCode == HttpStatusCode.NotFound)
                throw new LauncherException("Release が見つかりません。リポジトリが非公開か、まだ Release が 1 つもありません。");

            failure = resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                ? "GitHub の取得回数の上限（1 時間に 60 回）に達しました。"
                : $"GitHub がエラーを返しました（{(int)resp.StatusCode}）。";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            failure = "GitHub への接続がタイムアウトしました。";
        }
        catch (HttpRequestException)
        {
            failure = "GitHub に接続できませんでした。";
        }

        // 1. 前回の情報があればそれを使う
        if (cached is not null)
            return ParseRelease(cached.Json, game) with { Notice = failure + "前回取得した情報を表示しています。" };

        // 2. API を使わずにタグ名だけ調べ、添付ファイル名をテンプレートから組み立てる
        if (game.Asset is { } template && template.Contains("{tag}") && !template.Contains('*'))
        {
            try
            {
                var tag = await ResolveLatestTagAsync(game.Repo, ct);
                var asset = template.Replace("{tag}", tag);
                var url = $"https://github.com/{game.Repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(asset)}";
                return new ReleaseInfo(tag, null, null, null, asset, url, null)
                {
                    Notice = failure + "更新内容とサイズは表示できません。",
                };
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // 下のエラーにまとめる
            }
        }

        throw new LauncherException(failure + "しばらくしてから「再読み込み」してください。");
    }

    /// <summary>/releases/latest のリダイレクト先（/releases/tag/タグ名）からタグ名を読む。API の回数制限に数えられない。</summary>
    private async Task<string> ResolveLatestTagAsync(string repo, CancellationToken ct)
    {
        using var resp = await _noRedirect.GetAsync($"https://github.com/{repo}/releases/latest", ct);
        var location = resp.Headers.Location ?? throw new LauncherException("最新版のタグ名を取得できませんでした。");
        var abs = location.IsAbsoluteUri ? location : new Uri(new Uri("https://github.com"), location);
        const string marker = "/releases/tag/";
        var path = abs.AbsolutePath;
        var i = path.IndexOf(marker, StringComparison.Ordinal);
        if (i < 0) throw new LauncherException("最新版のタグ名を取得できませんでした。");
        return Uri.UnescapeDataString(path[(i + marker.Length)..]);
    }

    private static ReleaseInfo ParseRelease(string json, GameEntry game)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? throw new LauncherException("タグ名が空の Release です。");
        var name = GetString(root, "name");
        var body = GetString(root, "body");
        DateTimeOffset? published = root.TryGetProperty("published_at", out var p)
                                    && p.ValueKind == JsonValueKind.String
                                    && p.TryGetDateTimeOffset(out var d)
            ? d
            : null;

        var assets = new List<Asset>();
        if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in arr.EnumerateArray())
            {
                var aName = GetString(a, "name");
                var aUrl = GetString(a, "browser_download_url");
                if (aName is null || aUrl is null) continue;
                var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
                assets.Add(new Asset(aName, aUrl, size));
            }
        }

        Asset? chosen = null;
        if (!string.IsNullOrWhiteSpace(game.Asset))
        {
            var rx = BuildAssetRegex(game.Asset, tag);
            chosen = assets.FirstOrDefault(a => rx.IsMatch(a.Name));
        }

        if (chosen is null)
        {
            var zips = assets.Where(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).ToList();
            // 名前の指定が合わなくても、zip が 1 つしかなければそれを使う
            if (zips.Count == 1 || (zips.Count > 0 && string.IsNullOrWhiteSpace(game.Asset)))
                chosen = zips[0];
        }

        if (chosen is null)
        {
            throw new LauncherException(assets.Count == 0
                ? $"最新の Release（{tag}）にファイルが添付されていません。"
                : $"最新の Release（{tag}）に該当する zip が見つかりません（探した名前: {game.Asset}）。");
        }

        return new ReleaseInfo(tag, name, body, published, chosen.Name, chosen.Url, chosen.Size);
    }

    private static Regex BuildAssetRegex(string pattern, string tag)
    {
        var escaped = Regex.Escape(pattern)
            .Replace(Regex.Escape("{tag}"), Regex.Escape(tag))
            .Replace(@"\*", ".*");
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string? GetString(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private void Store(string repo, CachedRelease entry)
    {
        lock (_lock)
        {
            _cache[repo] = entry;
            try
            {
                AppPaths.WriteAllTextAtomic(AppPaths.ReleaseCacheFile, JsonSerializer.Serialize(_cache, AppPaths.Json));
            }
            catch (IOException)
            {
                // キャッシュが書けなくても動作には困らない
            }
        }
    }

    private static Dictionary<string, CachedRelease> LoadCache()
    {
        try
        {
            if (File.Exists(AppPaths.ReleaseCacheFile))
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, CachedRelease>>(
                    File.ReadAllText(AppPaths.ReleaseCacheFile), AppPaths.Json);
                if (d is not null) return new Dictionary<string, CachedRelease>(d, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception)
        {
            // 壊れていたら作り直す
        }
        return new Dictionary<string, CachedRelease>(StringComparer.OrdinalIgnoreCase);
    }
}
