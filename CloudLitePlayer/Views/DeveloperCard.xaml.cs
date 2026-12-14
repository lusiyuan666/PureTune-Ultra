using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

public partial class DeveloperCard : UserControl
{
    public DeveloperCard()
    {
        InitializeComponent();
        DockPanel.SetDock(Badge, BuildInfo.Header ? Dock.Top : Dock.Bottom);
        if (!BuildInfo.Ultra) BrandPanel.Visibility = Visibility.Collapsed;
    }

    private void OpenRepository(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(UpdateConfig.Homepage) { UseShellExecute = true }); }
        catch { MessageBox.Show("无法打开浏览器，请访问 " + UpdateConfig.Homepage); }
    }
}
