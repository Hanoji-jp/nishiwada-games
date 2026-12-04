using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NishiwadaLauncher.Core;

/// <summary>GitHub Releases から最新版の情報を取る。</summary>
public sealed partial class GitHubService
{
    /// <summary>この時間内に取った情報は、再読み込みを押さない限りそのまま使う（API の回数制限対策）。</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _http;
    private readonly HttpClient _noRedirect;
    private readonly object _lock = new();

    /// <summary>API の URL ごとの前回の応答。</summary>
    private readonly Dictionary<string, CachedRelease> _cache;

    /// <summary>取得中の URL。同じリポジトリのゲームが何本あっても、問い合わせは 1 回で済ませる。</summary>
    private readonly Dictionary<string, Task<Fetched>> _inflight = new(StringComparer.OrdinalIgnoreCase);

    public sealed class CachedRelease
    {
        public string? ETag { get; set; }
        public string Json { get; set; } = "";
        public DateTimeOffset FetchedAt { get; set; }
    }

    private sealed record Asset(string Name, string Url, long Size);

    /// <param name="Json">応答（失敗したときは前回の応答。どちらもなければ null）</param>
    /// <param name="Failure">失敗したときの理由</param>
    private sealed record Fetched(string? Json, string? Failure, bool NotFound = false);

    [GeneratedRegex(@"href=""(/[^/""]+/[^/""]+/releases/download/[^""]+)""")]
    private static partial Regex DownloadHref();

    public GitHubService(HttpClient http)
    {
        _http = http;
        _noRedirect = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = RequestTimeout,
        };
        _noRedirect.DefaultRequestHeaders.UserAgent.ParseAdd(AppPaths.UserAgent);
        _cache = LoadCache();
    }

    public async Task<ReleaseInfo> GetLatestAsync(GameEntry game, bool force, CancellationToken ct)
    {
        var prefix = Prefix(game);
        var url = prefix is null
            ? $"https://api.github.com/repos/{game.Repo}/releases/latest"
            : $"https://api.github.com/repos/{game.Repo}/releases?per_page=100";

        var fetched = await FetchAsync(url, force).WaitAsync(ct);

        if (fetched.NotFound)
        {
            throw new LauncherException(prefix is null
                ? "Release が見つかりません。リポジトリが非公開か、まだ Release が 1 つもありません。"
                : "リポジトリが見つかりません。名前が間違っているか、非公開になっています。");
        }

        if (fetched.Json is { } json)
        {
            var info = prefix is null ? ParseRelease(json, game) : PickFromList(json, game, prefix);
            return fetched.Failure is null ? info : info with { Notice = fetched.Failure + "前回取得した情報を表示しています。" };
        }

        // 前回の情報もないときは、API を使わずに調べる
        var failure = fetched.Failure ?? "";
        try
        {
            return await GetLatestWithoutApiAsync(game, ct) with { Notice = failure + "更新内容とサイズは表示できません。" };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // 下のエラーにまとめる
        }

        throw new LauncherException(failure + "しばらくしてから「再読み込み」してください。");
    }

    private static string? Prefix(GameEntry game) =>
        string.IsNullOrWhiteSpace(game.TagPrefix) ? null : game.TagPrefix.Trim();

    // ---- API ----

    private Task<Fetched> FetchAsync(string url, bool force)
    {
        lock (_lock)
        {
            _cache.TryGetValue(url, out var cached);
            if (!force && cached is not null && DateTimeOffset.Now - cached.FetchedAt < FreshFor)
                return Task.FromResult(new Fetched(cached.Json, null));

            if (_inflight.TryGetValue(url, out var running))
                return running;

            var task = FetchCoreAsync(url, cached);
            _inflight[url] = task;
            _ = task.ContinueWith(_ =>
            {
                lock (_lock) _inflight.Remove(url);
            }, TaskScheduler.Default);
            return task;
        }
    }

    private async Task<Fetched> FetchCoreAsync(string url, CachedRelease? cached)
    {
        string failure;
        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            if (cached?.ETag is { } etag)
                req.Headers.TryAddWithoutValidation("If-None-Match", etag);

            using var resp = await _http.SendAsync(req, cts.Token);

            if (resp.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                Store(url, new CachedRelease { ETag = cached.ETag, Json = cached.Json, FetchedAt = DateTimeOffset.Now });
                return new Fetched(cached.Json, null);
            }

            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(cts.Token);
                Store(url, new CachedRelease { ETag = resp.Headers.ETag?.ToString(), Json = json, FetchedAt = DateTimeOffset.Now });
                return new Fetched(json, null);
            }

            if (resp.StatusCode == HttpStatusCode.NotFound)
                return new Fetched(null, null, NotFound: true);

            failure = resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                ? "GitHub の取得回数の上限（1 時間に 60 回）に達しました。"
                : $"GitHub がエラーを返しました（{(int)resp.StatusCode}）。";
        }
        catch (OperationCanceledException)
        {
            failure = "GitHub への接続がタイムアウトしました。";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            failure = "GitHub に接続できませんでした。";
        }

        return new Fetched(cached?.Json, failure);
    }

    // ---- API を使わない予備の方法（回数制限に数えられない） ----

    /// <summary>
    /// タグ名をリダイレクトか Atom フィードから調べ、添付ファイルを Release ページの一覧から読む。
    /// 更新内容・公開日・サイズは分からない。
    /// </summary>
    internal async Task<ReleaseInfo> GetLatestWithoutApiAsync(GameEntry game, CancellationToken ct)
    {
        var prefix = Prefix(game);
        var tag = prefix is null
            ? await ResolveLatestTagAsync(game.Repo, ct)
            : await ResolveTagFromFeedAsync(game.Repo, prefix, ct);

        List<Asset> assets;
        try
        {
            assets = await ListAssetsFromPageAsync(game.Repo, tag, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            assets = [];
        }

        // ページが読めなかったときは、添付ファイル名をテンプレートから組み立てる
        if (assets.Count == 0 && game.Asset is { } template && template.Contains("{tag}") && !template.Contains('*'))
        {
            var name = template.Replace("{tag}", tag);
            assets.Add(new Asset(name, DownloadUrl(game.Repo, tag, name), 0));
        }

        var chosen = ChooseAsset(assets, game, tag);
        return new ReleaseInfo(tag, null, null, null, chosen.Name, chosen.Url, chosen.Size > 0 ? chosen.Size : null);
    }

    /// <summary>/releases/latest のリダイレクト先（/releases/tag/タグ名）からタグ名を読む。</summary>
    private async Task<string> ResolveLatestTagAsync(string repo, CancellationToken ct)
    {
        using var resp = await _noRedirect.GetAsync($"https://github.com/{repo}/releases/latest", ct);
        var location = resp.Headers.Location ?? throw new LauncherException("最新版のタグ名を取得できませんでした。");
        var abs = location.IsAbsoluteUri ? location : new Uri(new Uri("https://github.com"), location);
        return TagFromUrl(abs) ?? throw new LauncherException("最新版のタグ名を取得できませんでした。");
    }

    /// <summary>releases.atom（新しい順に 10 件）から、タグが prefix で始まる一番新しいものを探す。</summary>
    private async Task<string> ResolveTagFromFeedAsync(string repo, string prefix, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        var xml = await _http.GetStringAsync($"https://github.com/{repo}/releases.atom", cts.Token);
        XNamespace atom = "http://www.w3.org/2005/Atom";
        var tags = XDocument.Parse(xml).Root?.Elements(atom + "entry")
                       .Select(e => e.Elements(atom + "link").FirstOrDefault()?.Attribute("href")?.Value)
                       .Select(h => Uri.TryCreate(h, UriKind.Absolute, out var u) ? TagFromUrl(u) : null)
                       .OfType<string>()
                   ?? [];
        return tags.FirstOrDefault(t => t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
               ?? throw new LauncherException("最新版のタグ名を取得できませんでした。");
    }

    /// <summary>Release ページが後から読み込む添付ファイル一覧（HTML）から、ダウンロード URL を拾う。</summary>
    private async Task<List<Asset>> ListAssetsFromPageAsync(string repo, string tag, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        var html = await _http.GetStringAsync(
            $"https://github.com/{repo}/releases/expanded_assets/{Uri.EscapeDataString(tag)}", cts.Token);

        var assets = new List<Asset>();
        foreach (Match m in DownloadHref().Matches(html))
        {
            var url = "https://github.com" + WebUtility.HtmlDecode(m.Groups[1].Value);
            var name = Uri.UnescapeDataString(url[(url.LastIndexOf('/') + 1)..]);
            if (assets.All(a => a.Url != url))
                assets.Add(new Asset(name, url, 0));
        }
        return assets;
    }

    private static string? TagFromUrl(Uri url)
    {
        const string marker = "/releases/tag/";
        var path = url.AbsolutePath;
        var i = path.IndexOf(marker, StringComparison.Ordinal);
        return i < 0 ? null : Uri.UnescapeDataString(path[(i + marker.Length)..]);
    }

    private static string DownloadUrl(string repo, string tag, string name) =>
        $"https://github.com/{repo}/releases/download/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(name)}";

    // ---- 応答の読み取り ----

    private static ReleaseInfo ParseRelease(string json, GameEntry game)
    {
        using var doc = JsonDocument.Parse(json);
        return ReadRelease(doc.RootElement, game);
    }

    /// <summary>Release 一覧から、タグが prefix で始まる一番新しい正式版を選ぶ。</summary>
    private static ReleaseInfo PickFromList(string json, GameEntry game, string prefix)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new LauncherException("GitHub から思わぬ形の応答が返りました。");

        JsonElement? best = null;
        var bestAt = DateTimeOffset.MinValue;
        var onlyPrerelease = false;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var tag = GetString(r, "tag_name");
            if (tag is null || !tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || IsTrue(r, "draft"))
                continue;
            if (IsTrue(r, "prerelease"))
            {
                onlyPrerelease = true;
                continue;
            }

            var at = GetDate(r, "published_at") ?? GetDate(r, "created_at") ?? DateTimeOffset.MinValue;
            if (best is null || at > bestAt)
            {
                best = r;
                bestAt = at;
            }
        }

        if (best is null)
        {
            throw new LauncherException(onlyPrerelease
                ? $"「プレリリース」になっている Release しかありません（タグ「{prefix}…」）。正式な Release にしてください。"
                : $"まだ Release がありません（タグが「{prefix}」で始まる Release を探しました）。");
        }

        return ReadRelease(best.Value, game);
    }

    private static ReleaseInfo ReadRelease(JsonElement root, GameEntry game)
    {
        var tag = GetString(root, "tag_name") ?? throw new LauncherException("タグ名が空の Release です。");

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

        var chosen = ChooseAsset(assets, game, tag);
        return new ReleaseInfo(tag, GetString(root, "name"), GetString(root, "body"), GetDate(root, "published_at"),
            chosen.Name, chosen.Url, chosen.Size);
    }

    private static Asset ChooseAsset(List<Asset> assets, GameEntry game, string tag)
    {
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

        return chosen ?? throw new LauncherException(assets.Count == 0
            ? $"最新の Release（{tag}）にファイルが添付されていません。"
            : $"最新の Release（{tag}）に該当する zip が見つかりません（探した名前: {game.Asset}）。");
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

    private static bool IsTrue(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? GetDate(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTimeOffset(out var d)
            ? d
            : null;

    // ---- キャッシュ ----

    private void Store(string url, CachedRelease entry)
    {
        lock (_lock)
        {
            _cache[url] = entry;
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
