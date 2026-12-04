using System.Text;
using System.Windows;

namespace NishiwadaLauncher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Shift_JIS（CP932）のファイル名が入った zip を読むため
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show("予期しないエラーが発生しました。\n\n" + args.Exception.Message, "Nishiwada Games",
                MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        base.OnStartup(e);
    }
}
