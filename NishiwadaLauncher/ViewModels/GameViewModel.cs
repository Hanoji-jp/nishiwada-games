using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using NishiwadaLauncher.Core;

namespace NishiwadaLauncher.ViewModels;

public sealed class GameViewModel : ObservableObject
{
    private static readonly string[] Palette = ["#E5533D", "#3D8BE5", "#2BB673", "#A66BFF", "#F2A93B", "#18B6C9"];

    private readonly LauncherContext _ctx;
    private CancellationTokenSource? _cts;
    private Process? _process;

    private InstallRecord? _installed;
    private ReleaseInfo? _release;
    private IReadOnlyList<NoteLine> _notes = [];
    private string? _releaseError;
    private bool _isChecking;
    private bool _isBusy;
    private bool _isRunning;
    private double _progress;
    private bool _progressIndeterminate;
    private string _progressText = "";

    public GameViewModel(GameEntry entry, LauncherContext ctx)
    {
        Entry = entry;
        _ctx = ctx;
        _installed = ctx.Install.GetRecord(entry.Id);

        var accent = ParseColor(entry.Color) ?? ParseColor(Palette[Math.Abs(StableHash(entry.Id)) % Palette.Length])!.Value;
        AccentBrush = Freeze(new SolidColorBrush(accent));
        HeroBrush = Freeze(new LinearGradientBrush(accent, Darken(accent, 0.28), new Point(0, 0), new Point(1, 1)));

        PrimaryCommand = new RelayCommand(() => _ = PrimaryAsync(), () => CanPrimary);
        PlayCommand = new RelayCommand(Play, () => IsInstalled && !IsBusy && !IsRunning);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        OpenFolderCommand = new RelayCommand(OpenFolder, () => IsInstalled);
        UninstallCommand = new RelayCommand(Uninstall, () => IsInstalled && !IsBusy && !IsRunning);
        OpenReleasesCommand = new RelayCommand(() => OpenUrl(ReleasesUrl));
    }

    public GameEntry Entry { get; }

    /// <summary>一覧の項目名（スクリーンリーダーなどが読み上げる）。</summary>
    public override string ToString() => $"{Title}、{StatusText}";

    public RelayCommand PrimaryCommand { get; }
    public RelayCommand PlayCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand UninstallCommand { get; }
    public RelayCommand OpenReleasesCommand { get; }

    // ---- 表示用 ----

    public string Title => Entry.Title;
    public string RepoText => Entry.Repo;
    public string? Description => Entry.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Entry.Description);
    public string? Image => string.IsNullOrWhiteSpace(Entry.Image) ? null : Entry.Image;
    public bool HasImage => Image is not null;
    public Brush AccentBrush { get; }
    public Brush HeroBrush { get; }

    public string Initial
    {
        get
        {
            var t = Title.Trim();
            if (t.Length == 0) return "?";
            return (char.IsHighSurrogate(t[0]) && t.Length > 1 ? t[..2] : t[..1]).ToUpperInvariant();
        }
    }

    public bool IsInstalled => _installed is not null;
    public bool IsBusy => _isBusy;
    public bool IsRunning => _isRunning;
    public bool IsChecking => _isChecking;

    public bool HasUpdate =>
        _installed is not null && _release is not null && !string.Equals(_installed.Tag, _release.Tag, StringComparison.Ordinal);

    public string InstalledVersionText => _installed is null ? "—" : VersionOf(_installed.Tag);

    public string LatestVersionText => _release is not null ? VersionOf(_release.Tag) : _isChecking ? "確認中…" : "—";

    public string PublishedText => _release?.PublishedAt is { } d ? d.ToLocalTime().ToString("yyyy/MM/dd") + " 公開" : "";

    public string SizeText => _release?.Size is > 0 ? AppPaths.FormatBytes(_release.Size.Value) : "—";

    public IReadOnlyList<NoteLine> ReleaseNotes => _notes;
    public bool HasReleaseNotes => _notes.Count > 0;

    public string? ReleaseError => _releaseError;
    public bool HasError => _releaseError is not null;

    public string? Notice => _release?.Notice;
    public bool HasNotice => Notice is not null && !HasError;

    public string StatusText =>
        _isRunning ? "プレイ中"
        : _isBusy ? "インストール中…"
        : HasUpdate ? $"更新あり  {VersionOf(_installed!.Tag)} → {VersionOf(_release!.Tag)}"
        : _installed is not null ? $"インストール済み  {VersionOf(_installed.Tag)}"
        : _isChecking ? "確認中…"
        : _releaseError is not null ? "情報を取得できません"
        : "未インストール";

    public string PrimaryText =>
        _isRunning ? "プレイ中"
        : _isBusy ? "処理中…"
        : HasUpdate ? "更新する"
        : _installed is not null ? "プレイ"
        : "インストール";

    public bool CanPrimary =>
        !_isRunning && !_isBusy && (_installed is not null || _release is not null);

    public bool ShowPlayAnyway => HasUpdate && !_isBusy && !_isRunning;
    public bool ShowInstalledActions => _installed is not null && !_isBusy;

    public double Progress
    {
        get => _progress;
        private set => Set(ref _progress, value);
    }

    public bool ProgressIndeterminate
    {
        get => _progressIndeterminate;
        private set => Set(ref _progressIndeterminate, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => Set(ref _progressText, value);
    }

    // ---- 処理 ----

    public async Task CheckLatestAsync(bool force)
    {
        _isChecking = true;
        _releaseError = null;
        NotifyAll();
        try
        {
            _release = await _ctx.GitHub.GetLatestAsync(Entry, force, CancellationToken.None);
            _notes = NoteLine.Parse(_release.Body);
        }
        catch (LauncherException ex)
        {
            _releaseError = ex.Message;
        }
        catch (Exception ex)
        {
            _releaseError = "最新版を確認できませんでした。" + ex.Message;
        }
        finally
        {
            _isChecking = false;
            NotifyAll();
        }
    }

    /// <summary>ランチャーの外で起動済みのゲームも「プレイ中」として扱う。</summary>
    public void AttachRunningProcess()
    {
        var p = _ctx.Install.FindRunningProcess(Entry.Id);
        if (p is not null) Track(p);
    }

    private async Task PrimaryAsync()
    {
        if (_installed is not null && !HasUpdate)
        {
            Play();
            return;
        }
        await InstallAsync();
    }

    private async Task InstallAsync()
    {
        if (_release is null) return;
        if (_ctx.Install.FindRunningProcess(Entry.Id) is { } running)
        {
            running.Dispose();
            MessageBox.Show($"{Title} が起動中です。ゲームを終了してから更新してください。", "Nishiwada Games",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var wasUpdate = _installed is not null;
        _cts = new CancellationTokenSource();
        _isBusy = true;
        Progress = 0;
        ProgressIndeterminate = true;
        ProgressText = "準備中…";
        NotifyAll();

        var progress = new Progress<InstallProgress>(p =>
        {
            ProgressText = p.Text;
            ProgressIndeterminate = p.Percent is null;
            if (p.Percent is { } v) Progress = v;
        });

        try
        {
            _installed = await _ctx.Install.InstallAsync(Entry, _release, progress, _cts.Token);
            _ctx.SetStatus(wasUpdate
                ? $"{Title} を {VersionOf(_installed.Tag)} に更新しました"
                : $"{Title} {VersionOf(_installed.Tag)} をインストールしました");
        }
        catch (OperationCanceledException)
        {
            _ctx.SetStatus("キャンセルしました");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"{Title} のインストールに失敗しました。\n\n{ex.Message}", "Nishiwada Games",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _isBusy = false;
            _cts.Dispose();
            _cts = null;
            NotifyAll();
        }
    }

    private void Play()
    {
        var exe = _ctx.Install.GetExePath(Entry.Id);
        if (exe is null || !File.Exists(exe))
        {
            MessageBox.Show("実行ファイルが見つかりません。いったんアンインストールして、もう一度インストールしてください。",
                "Nishiwada Games", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var p = Process.Start(new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = true,
            });
            if (p is not null) Track(p);
            _ctx.SetStatus($"{Title} を起動しました");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"{Title} を起動できませんでした。\n\n{ex.Message}", "Nishiwada Games",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Track(Process p)
    {
        try
        {
            p.EnableRaisingEvents = true;
            p.Exited += (_, _) => Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_process, p)) return;
                _process = null;
                _isRunning = false;
                p.Dispose();
                NotifyAll();
            });
            if (p.HasExited) return;
        }
        catch (Exception)
        {
            // 終了を見張れないプロセスは追いかけない
            return;
        }

        _process?.Dispose();
        _process = p;
        _isRunning = true;
        NotifyAll();
    }

    private void OpenFolder()
    {
        var dir = _ctx.Install.GameDir(Entry.Id);
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void Uninstall()
    {
        var answer = MessageBox.Show(
            $"{Title} をアンインストールしますか？\n\nゲームのフォルダに保存されたセーブデータや設定も消えます。",
            "アンインストール", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            _ctx.Install.Uninstall(Entry.Id);
            _installed = null;
            _ctx.SetStatus($"{Title} をアンインストールしました");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"アンインストールできませんでした（ゲームが起動したままかもしれません）。\n\n{ex.Message}",
                "Nishiwada Games", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        NotifyAll();
    }

    /// <summary>画面に出すバージョン。タグの頭の TagPrefix（"tankace-" など）は省く。</summary>
    private string VersionOf(string tag) =>
        Entry.TagPrefix is { Length: > 0 } p && tag.Length > p.Length && tag.StartsWith(p, StringComparison.OrdinalIgnoreCase)
            ? tag[p.Length..]
            : tag;

    /// <summary>1 つのリポジトリに複数のゲームがあるときは、このゲームの Release だけに絞って開く。</summary>
    private string ReleasesUrl =>
        Entry.TagPrefix is { Length: > 0 } p
            ? $"https://github.com/{Entry.Repo}/releases?q={Uri.EscapeDataString(p)}&expanded=true"
            : $"https://github.com/{Entry.Repo}/releases";

    private static void OpenUrl(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static Color? ParseColor(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try
        {
            return (Color)ColorConverter.ConvertFromString(s);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static Color Darken(Color c, double f) =>
        Color.FromRgb((byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));

    private static int StableHash(string s)
    {
        unchecked
        {
            var h = 17;
            foreach (var ch in s) h = h * 31 + ch;
            return h == int.MinValue ? 0 : h;
        }
    }

    private static T Freeze<T>(T brush) where T : Freezable
    {
        brush.Freeze();
        return brush;
    }
}
