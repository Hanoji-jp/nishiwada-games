using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace NishiwadaLauncher.Core;

/// <summary>ダウンロード・展開・起動ファイルの特定・アンインストール。</summary>
public sealed class InstallService
{
    /// <summary>ゲーム本体ではない exe（自動で探すときに除外する）。</summary>
    private static readonly string[] HelperExeWords =
    [
        "unitycrashhandler", "unins", "vc_redist", "vcredist", "dxsetup", "dxwebsetup",
        "crashpad", "crashreportclient", "prereq",
    ];

    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly Dictionary<string, InstallRecord> _records;

    public InstallService(HttpClient http)
    {
        _http = http;
        _records = LoadRecords();
    }

    public string GameDir(string id) => Path.Combine(AppPaths.Games, id);

    public InstallRecord? GetRecord(string id) =>
        _records.TryGetValue(id, out var r) && Directory.Exists(GameDir(id)) ? r : null;

    public string? GetExePath(string id)
    {
        var record = GetRecord(id);
        if (record is null) return null;
        var path = Path.GetFullPath(Path.Combine(GameDir(id), record.ExeRelativePath));
        return AppPaths.IsInside(GameDir(id), path) ? path : null;
    }

    /// <summary>このゲームの exe が今動いていればその Process を返す。</summary>
    public Process? FindRunningProcess(string id)
    {
        var exe = GetExePath(id);
        if (exe is null) return null;
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            try
            {
                if (string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                    return p;
            }
            catch (Exception)
            {
                // 管理者権限のプロセスなどは調べられない
            }
            p.Dispose();
        }
        return null;
    }

    /// <summary>前回途中で終わったダウンロードや展開の残りを消す。</summary>
    public void CleanupLeftovers()
    {
        try
        {
            if (Directory.Exists(AppPaths.Downloads))
                ForceDeleteDirectory(AppPaths.Downloads);
            if (Directory.Exists(AppPaths.Games))
            {
                foreach (var dir in Directory.EnumerateDirectories(AppPaths.Games, ".*.staging"))
                    ForceDeleteDirectory(dir);
            }
        }
        catch (Exception)
        {
            // 消せなくても次回また試す
        }
    }

    public async Task<InstallRecord> InstallAsync(
        GameEntry game, ReleaseInfo release, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(AppPaths.Downloads);
        Directory.CreateDirectory(AppPaths.Games);
        var zipPath = Path.Combine(AppPaths.Downloads, game.Id + ".zip");
        var partPath = zipPath + ".part";
        var staging = Path.Combine(AppPaths.Games, "." + game.Id + ".staging");

        try
        {
            await DownloadAsync(release.DownloadUrl, partPath, release.Size, progress, ct);
            File.Move(partPath, zipPath, overwrite: true);

            if (Directory.Exists(staging)) ForceDeleteDirectory(staging);
            await Task.Run(() => Extract(zipPath, staging, progress, ct), ct);

            var newRoot = UnwrapSingleFolder(staging);
            var exeRelative = DetectExe(newRoot, game.Exe)
                              ?? throw new LauncherException("zip の中に起動できる exe が見つかりませんでした。");

            ct.ThrowIfCancellationRequested();
            // ここから先はキャンセルしない（途中で止めるとゲームのフォルダが中途半端になるため）
            progress.Report(new InstallProgress("配置中…", null));
            var target = GameDir(game.Id);
            await Task.Run(() => MergeInto(newRoot, target), CancellationToken.None);

            var record = new InstallRecord
            {
                Tag = release.Tag,
                ExeRelativePath = exeRelative,
                InstalledAt = DateTimeOffset.Now,
            };
            _records[game.Id] = record;
            SaveRecords();
            return record;
        }
        finally
        {
            TryDeleteFile(partPath);
            TryDeleteFile(zipPath);
            try
            {
                if (Directory.Exists(staging)) ForceDeleteDirectory(staging);
            }
            catch (Exception)
            {
                // 次回起動時に CleanupLeftovers で消す
            }
        }
    }

    public void Uninstall(string id)
    {
        var dir = GameDir(id);
        if (!AppPaths.IsInside(AppPaths.Games, dir))
            throw new LauncherException("インストール先のパスが正しくありません。");
        if (Directory.Exists(dir)) ForceDeleteDirectory(dir);
        _records.Remove(id);
        SaveRecords();
    }

    private async Task DownloadAsync(
        string url, string path, long? expectedSize, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        progress.Report(new InstallProgress("ダウンロードを開始しています…", null));

        // 一定時間まったくデータが来なければ止まったとみなす（全体の時間制限は付けない）
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        long done = 0;
        long? total = expectedSize;
        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            if (!resp.IsSuccessStatusCode)
                throw new LauncherException($"ダウンロードに失敗しました（{(int)resp.StatusCode}）。");

            total = resp.Content.Headers.ContentLength ?? expectedSize;
            await using var src = await resp.Content.ReadAsStreamAsync(stall.Token);
            await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);

            var buffer = new byte[1 << 16];
            long lastReport = -1000;
            while (true)
            {
                stall.CancelAfter(StallTimeout);
                var n = await src.ReadAsync(buffer, stall.Token);
                if (n == 0) break;
                await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                done += n;
                if (sw.ElapsedMilliseconds - lastReport >= 150)
                {
                    lastReport = sw.ElapsedMilliseconds;
                    progress.Report(DownloadProgress(done, total, sw.Elapsed));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LauncherException("ダウンロードが止まってしまいました。回線を確かめて、もう一度試してください。");
        }
        catch (HttpRequestException ex)
        {
            throw new LauncherException("ダウンロード中に接続が切れました。もう一度試してください。\n" + ex.Message);
        }
        catch (IOException ex) when (ex.InnerException is System.Net.Sockets.SocketException)
        {
            throw new LauncherException("ダウンロード中に接続が切れました。もう一度試してください。\n" + ex.Message);
        }
        progress.Report(DownloadProgress(done, total, sw.Elapsed));

        if (total is > 0 && done != total)
            throw new LauncherException("ダウンロードが途中で切れました。もう一度試してください。");
    }

    private static InstallProgress DownloadProgress(long done, long? total, TimeSpan elapsed)
    {
        var speed = elapsed.TotalSeconds > 0.5 ? $"（{AppPaths.FormatBytes((long)(done / elapsed.TotalSeconds))}/s）" : "";
        if (total is > 0)
        {
            return new InstallProgress(
                $"ダウンロード中  {AppPaths.FormatBytes(done)} / {AppPaths.FormatBytes(total.Value)}{speed}",
                done * 100.0 / total.Value);
        }
        return new InstallProgress($"ダウンロード中  {AppPaths.FormatBytes(done)}{speed}", null);
    }

    /// <summary>
    /// zip を展開する。Windows の「送る → 圧縮」で作った zip はファイル名が Shift_JIS なので、
    /// UTF-8 フラグのないエントリは CP932 として読む。区切りが \ の zip にも対応する。
    /// </summary>
    private static void Extract(string zipPath, string dest, IProgress<InstallProgress> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(dest);
        var destRoot = Path.GetFullPath(dest).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Read, Encoding.GetEncoding(932));
        var totalBytes = Math.Max(1, archive.Entries.Sum(e => e.Length));
        long doneBytes = 0;
        var lastPercent = -1;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (name.Length == 0) continue;

            var target = Path.GetFullPath(Path.Combine(destRoot, name));
            if (!target.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
                throw new LauncherException("zip に不正なパスが含まれているため展開を中止しました。");

            if (name.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);

            doneBytes += entry.Length;
            var percent = (int)(doneBytes * 100 / totalBytes);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                progress.Report(new InstallProgress($"展開中  {percent}%", percent));
            }
        }
    }

    /// <summary>zip の中身が 1 つのフォルダに包まれているだけなら、その中を本体として扱う。</summary>
    private static string UnwrapSingleFolder(string dir)
    {
        while (!Directory.EnumerateFiles(dir).Any())
        {
            var subs = Directory.GetDirectories(dir);
            if (subs.Length != 1) break;
            dir = subs[0];
        }
        return dir;
    }

    /// <summary>起動する exe を root からの相対パスで返す。</summary>
    public static string? DetectExe(string root, string? hint)
    {
        root = Path.GetFullPath(root);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            var h = hint.Replace('/', '\\').TrimStart('\\');
            if (h.Contains('\\'))
            {
                var p = Path.GetFullPath(Path.Combine(root, h));
                if (AppPaths.IsInside(root, p) && File.Exists(p))
                    return Path.GetRelativePath(root, p);
            }
            else
            {
                var match = Directory.EnumerateFiles(root, h, SearchOption.AllDirectories)
                    .OrderBy(Depth)
                    .FirstOrDefault();
                if (match is not null) return Path.GetRelativePath(root, match);
            }
        }

        var best = Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories)
            .Where(f =>
            {
                var n = Path.GetFileName(f).ToLowerInvariant();
                return !HelperExeWords.Any(n.Contains);
            })
            .OrderBy(Depth)
            .ThenByDescending(f => new FileInfo(f).Length)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        return best is null ? null : Path.GetRelativePath(root, best);

        int Depth(string f) => Path.GetRelativePath(root, f).Count(c => c == '\\');
    }

    /// <summary>
    /// 新しいファイルをゲームのフォルダに上書きで移す。zip に入っていないファイル
    /// （ゲームが自分で書いたセーブや設定）はそのまま残る。
    /// </summary>
    private static void MergeInto(string source, string target)
    {
        if (!Directory.Exists(target))
        {
            Directory.Move(source, target);
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var dst = Path.Combine(target, Path.GetRelativePath(source, file));
            try
            {
                if (File.Exists(dst)) File.SetAttributes(dst, FileAttributes.Normal);
                File.Move(file, dst, overwrite: true);
            }
            catch (IOException ex)
            {
                throw new LauncherException($"ファイルを置き換えられませんでした（ゲームが起動したままかもしれません）。\n{ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new LauncherException($"ファイルを置き換えられませんでした（ゲームが起動したままかもしれません）。\n{ex.Message}");
            }
        }
    }

    private static void ForceDeleteDirectory(string dir)
    {
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(f, FileAttributes.Normal); }
            catch (Exception) { /* 削除で失敗すればそこで分かる */ }
        }
        Directory.Delete(dir, recursive: true);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
            // 次回起動時に消す
        }
    }

    private void SaveRecords() =>
        AppPaths.WriteAllTextAtomic(AppPaths.InstallsFile, JsonSerializer.Serialize(_records, AppPaths.Json));

    private static Dictionary<string, InstallRecord> LoadRecords()
    {
        try
        {
            if (File.Exists(AppPaths.InstallsFile))
            {
                var d = JsonSerializer.Deserialize<Dictionary<string, InstallRecord>>(
                    File.ReadAllText(AppPaths.InstallsFile), AppPaths.Json);
                if (d is not null) return new Dictionary<string, InstallRecord>(d, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception)
        {
            // 壊れていたら空から
        }
        return new Dictionary<string, InstallRecord>(StringComparer.OrdinalIgnoreCase);
    }
}
