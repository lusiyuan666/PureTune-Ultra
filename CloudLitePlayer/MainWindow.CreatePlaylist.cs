using CloudLitePlayer.Models;
using System.Windows;
using System.Windows.Input;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private PlaylistItem? _likedPlaylist;
    private bool _creatingPlaylist;
    private MusicSource _creationSource;
    private string _creationAccount = "";
    private long _creationSession;

    private bool CreationAccountUnchanged() =>
        _activeSource == _creationSource && _creationAccount.Length > 0 &&
        Account(_creationSource) == _creationAccount &&
        _creationSession == (_creationSource == MusicSource.QQ ? _qq.LoginGeneration : _api.SessionRevision);

    private static bool IsLikes(PlaylistItem item) => item.IsMine && (item.Source == MusicSource.QQ
        ? item.ExternalKind == 201 || item.ExternalId == "liked" : item.ExternalKind == 5);

    private async void NavLiked_Click(object sender, RoutedEventArgs e)
    {
        if (_likedPlaylist is { } liked && liked.Source == _activeSource) await OpenPlaylistAsync(liked);
        else ShowToast("请先登录并等待喜欢的音乐加载完成");
    }

    private void NewPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_creatingPlaylist) return;
        if (CreatePlaylistEditor.IsVisible) { CreatePlaylistEditor.Visibility = Visibility.Collapsed; return; }
        if (_activeSource == MusicSource.QQ ? !_qq.HasCookie : !_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先登录音乐账号");
            return;
        }
        _creationSource = _activeSource;
        _creationAccount = Account(_creationSource);
        _creationSession = _creationSource == MusicSource.QQ ? _qq.LoginGeneration : _api.SessionRevision;
        if (_creationAccount.Length == 0) { ShowToast("请先登录音乐账号"); return; }
        NewPlaylistLabel.Text = _activeSource == MusicSource.QQ ? "新建 QQ 音乐歌单" : "新建网易云音乐歌单";
        CreatePlaylistEditor.Visibility = Visibility.Visible;
        NewPlaylistName.Clear();
        NewPlaylistName.Focus();
    }

    private void NewPlaylist_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; CreatePlaylist_Click(sender, e); }
        if (e.Key == Key.Escape) { e.Handled = true; CreatePlaylistEditor.Visibility = Visibility.Collapsed; }
    }

    private async void CreatePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_creatingPlaylist || !CreatePlaylistEditor.IsVisible) return;
        if (!CreationAccountUnchanged())
        {
            CreatePlaylistEditor.Visibility = Visibility.Collapsed;
            NewPlaylistName.Clear();
            ShowToast("账号已变更，请重新创建歌单");
            return;
        }
        string name = NewPlaylistName.Text.Trim();
        if (name.Length == 0) { ShowToast("请输入歌单名称"); return; }
        if (_userPlaylists.Any(p => p.IsMine && p.Name == name)) { ShowToast("已有同名歌单"); return; }
        bool qq = _activeSource == MusicSource.QQ;
        long userId = _api.CurrentUser.UserId;
        _creatingPlaylist = true;
        NewPlaylistName.IsEnabled = CreatePlaylistSubmit.IsEnabled = false;
        try
        {
            long id = qq ? await _qq.CreatePlaylistAsync(name) : await _api.CreatePlaylistAsync(name);
            if (!CreationAccountUnchanged()) return;
            if (id <= 0) { ShowToast("平台未确认创建，请刷新歌单后核对"); return; }
            for (int i = 0; i < 4; ++i)
            {
                if (i > 0) await Task.Delay(i * 350);
                if (!CreationAccountUnchanged()) return;
                var lists = qq ? await _qq.GetUserPlaylistsAsync() : await _api.GetUserPlaylistsAsync(userId);
                if (!CreationAccountUnchanged()) return;
                var item = lists.FirstOrDefault(p => p.IsMine && (qq ? p.ExternalKind : p.Id) == id);
                if (item == null) continue;
                if (!_userPlaylists.Any(p => p.Id == item.Id)) _userPlaylists.Insert(_likedPlaylist == null ? 0 : 1, item);
                SyncSidebarPlaylistGroups();
                SaveStartupCache();
                if (!_createdGroupOpen) ToggleCreatedHeader_Click(this, new RoutedEventArgs());
                ShowToast($"已创建歌单「{item.Name}」");
                return;
            }
            ShowToast("平台已受理，请稍后刷新歌单核对");
        }
        catch { if (CreationAccountUnchanged()) ShowToast("无法确认创建结果，请刷新歌单后核对"); }
        finally
        {
            _creatingPlaylist = false;
            CreatePlaylistEditor.Visibility = Visibility.Collapsed;
            NewPlaylistName.IsEnabled = CreatePlaylistSubmit.IsEnabled = true;
        }
    }
}
