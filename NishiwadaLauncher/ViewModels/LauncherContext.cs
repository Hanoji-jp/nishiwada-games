using System.Net;
using NishiwadaLauncher.Core;

namespace NishiwadaLauncher.ViewModels;

/// <summary>画面全体で共有するサービス。</summary>
public sealed class LauncherContext
{
    public HttpClient Http { get; }
    public GitHubService GitHub { get; }
    public InstallService Install { get; }
    public Action<string> SetStatus { get; set; } = _ => { };

    public LauncherContext()
    {
        Http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            // ダウンロードは時間がかかるので全体のタイムアウトは無し（個別にキャンセルする）
            Timeout = Timeout.InfiniteTimeSpan,
        };
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(AppPaths.UserAgent);
        GitHub = new GitHubService(Http);
        Install = new InstallService(Http);
    }
}
