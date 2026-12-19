using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

// Older shortcuts can start the player with --install or a Setup-like name.
// Today's launcher requires its full runtime. Only SetupHost can replace it safely.
public partial class InstallerWindow : Window
{
    public InstallerWindow()
    {
        InitializeComponent();
        ProductName.Text = BuildInfo.Product;
        Title = BuildInfo.Product + " 安装与更新";
    }

    private void ActionBtn_Click(object sender, RoutedEventArgs e)
    {
        string releases = UpdateConfig.Releases + "/latest";
        try
        {
            Process.Start(new ProcessStartInfo(releases) { UseShellExecute = true });
            StatusText.Text = "已打开发布页。下载后可关闭此窗口。";
        }
        catch { StatusText.Text = "请用浏览器访问 " + releases; }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
