using System.Collections.ObjectModel;
using NishiwadaLauncher.Core;

namespace NishiwadaLauncher.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private readonly LauncherContext _ctx = new();
    private GameViewModel? _selected;
    private string _status = "";
    private bool _isLoading;

    public MainViewModel()
    {
        _ctx.SetStatus = s => Status = s;
        RefreshCommand = new RelayCommand(() => _ = LoadAsync(force: true), () => !_isLoading);
    }

    public ObservableCollection<GameViewModel> Games { get; } = new();

    public GameViewModel? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value)) OnPropertyChanged(nameof(HasSelection));
        }
    }

    public bool HasSelection => _selected is not null;

    public bool IsEmpty => Games.Count == 0 && !_isLoading;

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public RelayCommand RefreshCommand { get; }

    public string VersionText => "v" + (typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "0");

    public async Task LoadAsync(bool force)
    {
        if (_isLoading) return;
        _isLoading = true;
        Status = "読み込み中…";
        NotifyAll();

        try
        {
            if (Games.Any(g => g.IsBusy))
            {
                // インストール中は一覧を作り直さず、最新版の確認だけする
                await Task.WhenAll(Games.Select(g => g.CheckLatestAsync(force)));
            }
            else
            {
                var previous = _selected?.Entry.Id;
                var (catalog, _) = await CatalogService.LoadAsync(_ctx.Http, CancellationToken.None);
                _ctx.Install.CleanupLeftovers();

                Games.Clear();
                foreach (var entry in catalog.Games)
                    Games.Add(new GameViewModel(entry, _ctx));
                Selected = Games.FirstOrDefault(g => g.Entry.Id == previous) ?? Games.FirstOrDefault();

                foreach (var g in Games) g.AttachRunningProcess();
                await Task.WhenAll(Games.Select(g => g.CheckLatestAsync(force)));
            }

            var updates = Games.Count(g => g.HasUpdate);
            var errors = Games.Count(g => g.HasError);
            Status = Games.Count == 0 ? ""
                : errors > 0 ? $"{errors} 本のゲームの情報を取得できませんでした"
                : updates > 0 ? $"{updates} 本のゲームに更新があります"
                : $"{Games.Count} 本のゲームを確認しました";
        }
        catch (Exception ex)
        {
            Status = "読み込みに失敗しました: " + ex.Message;
        }
        finally
        {
            _isLoading = false;
            NotifyAll();
        }
    }
}
