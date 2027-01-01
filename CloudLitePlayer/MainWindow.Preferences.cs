using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private const string HistoryTerms = "收听同步 QQ音乐最近播放 网易云音乐提交收听记录 听歌记录";
    private const string SpeedTerms = "并发速度 缓存性能 资源占用 模式 总并发 单个平台 后台自动 自定义 16 32";
    private const string UsageTerms = "资源与诊断 实时资源占用 工作集 内存缓存 清理 CPU GPU";
    private const string KeysTerms = "快捷键 全局热键 绑定 播放 暂停 下一首 上一首 音量 找回桌面歌词";
    private sealed record PreferencePage(string Id, string Title, string Keywords);
    private sealed record PreferenceGroup(string Title, string Icon, PreferencePage[] Pages);

    // Stable IDs keep history, links and scroll positions independent of display order.
    // Index only public labels and aliases. Never index text from account or path fields.
    private static readonly PreferenceGroup[] PreferenceGroups =
    [
        new("外观与界面", "\uE790", [
            new("Theme", "主题配色", "皮肤 明暗模式 跟随系统 主页底色 深色 浅色 柔和深灰 黑色 强调色 封面取色 自定义色值 红绿蓝 RGB HEX 经典配色 预设 流光沉浸 雅致红白 极简纯白 浅色流光 石墨深灰 纯粹极黑 深色流光"),
            new("Background", "主页背景", "背景效果 流光 图片 壁纸 纯色 封面 浓度 饱和度 模糊 亮度 缓慢流动 流动速度 切歌过渡"),
            new("Glass", "液态玻璃", "玻璃效果 透明度 毛玻璃 模糊强度 边缘高光 染色"),
            new("Fonts", "字体与侧栏", "界面字体 歌词字体 选择 搜索 导入 恢复默认 侧边栏 首页 每日推荐 本地音乐 音乐云盘 最近播放 喜欢 创建 收藏 歌单"),
            new("Library", "我的搭配", "皮肤 精选搭配 预设 保存 导入 导出 恢复经典 极简纯白 浅色流光 深色流光 纯粹极黑 专辑沉浸")]),
        new("歌词页", "\uE8D2", [
            new("Sweep", "换行与扫光", "提前换行 换行时机 上句唱完 下句开唱 等待 刷亮 歌词显示方式 纯逐行 自动 估算 真实逐字 逐字扫光速度 无级 渐变 柔和 快慢 轻缓 舒缓 明快 景深 模糊强度 聚焦"),
            new("Ink", "文字与翻译", "歌词字号 大小 歌词字体 翻译 译文 音译 拼音 罗马音 高亮颜色 专辑图片取色 自定义色值"),
            new("Scene", "背景与律动", "歌词底色 亮暗 背景效果 经典原版 流光 纯色 柔焦 图片模糊 封面律动 底部旋律 波形 音浪 自动隐藏播放控制 纯享封面"),
            new("Hdr", "HDR 高光", "HDR高亮 亮度 增强 强度 峰值 尼特 nit 背景 封面 屏幕"),
            new("Timing", "匹配校时", "本地音乐 自动匹配歌词 校准 延迟 偏移 提前 全局歌词时间 本曲时间 单曲覆盖 逐字 逐行 歌词同步")]),
        new("桌面歌词", "\uE7F4", [
            new("Layout", "窗口布局", "显示 开关 置顶 锁定 鼠标穿透 极简单行 单句 上下交替双行 原文译文 翻译 音译 沉浸滚动 游戏静态 对齐 居中 长句处理 行数 模糊"),
            new("Motion", "逐字与动效", "动画 逐字时机 高亮动效 卡拉OK 整句 跟随主歌词 换行 HDR 增强 已唱 亮度 减少动态效果 真实逐字 智能逐字 微浮逐字 纯色扫光 柔和扫光 沉浸逐字"),
            new("Typeface", "字体与描边", "字重 字号 大小 粗体 字距 间距 阴影 字体 跟随播放页 整体不透明度"),
            new("Color", "色彩与底板", "颜色 配色 高亮 已唱 未唱 译文 背景 颜色不透明度 底板不透明度 圆角 玻璃 透明 专辑色 高对比"),
            new("Visibility", "显隐规则", "窗口置顶 游戏 其他全屏窗口 自动隐藏 暂停时调暗 副屏 显示器 位置 自动吸附 延时隐藏 没有歌词 主歌词页")]),
        new("播放与音质", "\uE768", [
            new("Play", "播放行为", "暂停柔和淡出 时长 自动续播 歌曲漫游前确认 智能音源补全 无音源"),
            new("Output", "设备与音质", "音频输出设备 系统默认 耳机 扬声器 网易云音乐 QQ音乐 首选音质 无损 母带 臻品"),
            new("Effects", "音效与均衡器", "EQ 10段 均衡器 响度平衡 防削波 立体声 空间音效 3D 人声 低音 耳机"),
            new("Playlists", "歌单管理", "歌单顺序 手动排序 恢复官方顺序 跨平台曲目与排序备份 导入 导出")]),
        new("账号与服务", "\uE77B", [
            new("Accounts", "登录与收听同步", "登录与账号 自动保持登录状态 退出账号 扫码 微信 QQ 音乐 网易云音乐 高级 手动 Cookie " + HistoryTerms)]),
        new("下载与缓存", "\uE896", [
            new("Storage", "下载与播放缓存", "下载位置 路径 文件夹 播放缓存上限 自定义容量 清理 离线列表 待播清单 封面磁盘缓存 数据目录 普通缓存 普通播放自动缓存 自动缓存 " + SpeedTerms),
            new("Snapshots", "免费听歌与缓存快照", "网易云快照 QQ快照 网易云音乐 QQ音乐 权益期快照 看广告 一次广告 免费听歌 免费模式 免费听提醒 提醒范围 倒计时 自动缓存 自动保存快照 立即缓存 容量上限 会员 清理 记录")]),
        new("性能与游戏", "\uE9D9", [
            new("Render", "性能与资源", "刷新与呈现 刷新率 动画上限 帧率 FPS Hz 渲染 窗口呈现方式 兼容 极致性能 智能自适应 均衡 游戏极省 " + UsageTerms),
            new("Games", "游戏识别", "全屏 自动识别 切换 极省 退出恢复 指定程序 桌面歌词 游戏静态")]),
        new("通用与快捷键", "\uE713", [
            new("Startup", "启动与快捷键", "启动与托盘 登录 Windows 开机自启 开机启动 后台启动 自动续播 " + KeysTerms),
            new("Network", "网络与代理", "直连 代理失败 只读 查询 回退 仅本次运行 连接 网络诊断")]),
        new("版本与更新", "\uE895", [
            new("Updates", "更新设置", "当前版本 检查更新 自动更新 更新通道 正式版 Beta 测试版 关于 作者 开发者")])
    ];

    private readonly Dictionary<string, double> _preferenceOffsets = [];
    private readonly Dictionary<PreferenceGroup, string> _lastPreferenceTab = [];
    private readonly Dictionary<PreferenceGroup, Button> _preferenceButtons = [];
    private readonly Dictionary<string, Button> _tabButtons = [];
    private string _preferenceId = "";
    private string _desktopReturn = "Games";
    private PreferenceGroup? _preferenceGroup;
    private int _preferenceVisit;
    private bool _syncingSongPreferences;
    private bool _clearingSearch;
    private bool EditingAppearance => SkinBody.Visibility == Visibility.Visible;
    private bool HasDraftChanges => _skinDraft != null && _lookBefore != (Look, SkinWallpaper);

    private void BuildPreferenceMenu()
    {
        if (_preferenceButtons.Count != 0) return;
        for (int i = 0; i < PreferenceGroups.Length; i++)
        {
            var group = PreferenceGroups[i];
            if (i % 3 == 0)
            {
                var heading = new TextBlock {
                    Text = i == 0 ? "个性化" : i == 3 ? "音乐与资料" : "应用",
                    FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(13, 15, 0, 5)
                };
                heading.SetResourceReference(TextBlock.ForegroundProperty, "GlassDetailText");
                PrefRail.Children.Add(heading);
            }
            var icon = new TextBlock {
                Text = group.Icon, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 17, Width = 29, VerticalAlignment = VerticalAlignment.Center
            };
            var dot = new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3) };
            dot.SetResourceReference(BackgroundProperty, "ThemeAccentBrush");
            DockPanel.SetDock(dot, Dock.Right);
            var label = new DockPanel();
            label.Children.Add(dot);
            label.Children.Add(icon);
            label.Children.Add(new TextBlock { Text = group.Title, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button {
                Content = label, Style = (Style)SettingsContent.FindResource("PrefNav"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(button, group.Title);
            button.Click += (_, _) => GoToPreference(_lastPreferenceTab.GetValueOrDefault(group, group.Pages[0].Id));
            PrefRail.Children.Add(button);
            _preferenceButtons.Add(group, button);
        }
    }

    private void PreferenceRail_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.HeightChanged || e.NewSize.Height <= 0 || PrefRail == null) return;
        // Only the available height controls density. The selected page never sizes the rail.
        var height = e.NewSize.Height;
        bool compact = height < 485;
        var buttonHeight = Math.Clamp(Math.Floor((height - (compact ? 75 : 111)) / 9), 29, 43);
        foreach (var heading in PrefRail.Children.OfType<TextBlock>())
        {
            heading.Height = compact ? 19 : 20;
            heading.Margin = compact ? new Thickness(13, 4, 0, 2) : new Thickness(13, 13, 0, 4);
        }
        foreach (var button in _preferenceButtons.Values)
        {
            button.Padding = new Thickness(13, 0, 13, 0);
            button.Height = buttonHeight - 2;
        }
    }

    private void PaintPreferenceMenu(PreferenceGroup group)
    {
        if (group != _preferenceGroup)
        {
            PrefTabs.Children.Clear();
            _tabButtons.Clear();
            if (group.Pages.Length > 1)
            {
                foreach (var page in group.Pages)
                {
                    var button = new Button { Content = page.Title, Tag = page.Id, Style = (Style)SettingsContent.FindResource("PrefTab") };
                    button.Click += PreferenceLink_Click;
                    _tabButtons.Add(page.Id, button);
                    PrefTabs.Children.Add(button);
                }
            }
            _preferenceGroup = group;
            SetTabRow(false);
        }
        foreach (var (g, button) in _preferenceButtons)
        {
            bool active = g == group;
            if (active) button.SetResourceReference(BackgroundProperty, "ThemeAccentSoftBrush");
            else button.ClearValue(BackgroundProperty);
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            var row = (DockPanel)button.Content;
            row.Children[0].Visibility = active ? Visibility.Visible : Visibility.Hidden;
            ((TextBlock)row.Children[1]).SetResourceReference(TextBlock.ForegroundProperty, active ? "ThemeAccentBrush" : "ThemeTextSecondary");
            AutomationProperties.SetItemStatus(button, active ? "已选中" : "");
        }
        foreach (var (id, button) in _tabButtons)
        {
            bool active = id == _preferenceId;
            button.SetResourceReference(ForegroundProperty, active ? "ThemeTextPrimary" : "GlassDetailText");
            if (active) button.SetResourceReference(BorderBrushProperty, "ThemeAccentBrush");
            else button.ClearValue(BorderBrushProperty);
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetItemStatus(button, active ? "已选中" : "");
        }
        PanelTitle.Text = group.Title;
    }

    private ScrollViewer CurrentPreferenceScroll => DesktopEditorHost.Content is DesktopLyricsEditor editor
        ? editor.Scroller : EditingAppearance ? SkinScroll : SettingsScroll;

    private void RememberPreference()
    {
        if (_preferenceId.Length == 0) return;
        var viewer = CurrentPreferenceScroll;
        CancelWheelScroll(viewer);
        _preferenceOffsets[_preferenceId] = viewer.VerticalOffset;
    }

    private void BeginPanel()
    {
        BuildPreferenceMenu();
        ClearQueryText();
        _preferenceId = "";
        GoToPreference(_lastPreferenceTab.GetValueOrDefault(_preferenceGroup ?? PreferenceGroups[0], "Theme"));
    }

    private static void ShowPreferencePanel(Panel host, string key)
    {
        foreach (FrameworkElement item in host.Children)
            if (item.Tag is string tag) item.Visibility = key == tag ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetTabRow(bool searching)
    {
        bool hasTabs = _preferenceGroup?.Pages.Length > 1;
        PreferenceTabRow.Height = new GridLength(searching || hasTabs ? 46 : 0);
        PrefTabs.Visibility = !searching && hasTabs ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FocusPreference()
    {
        if (_tabButtons.TryGetValue(_preferenceId, out var tab)) tab.Focus();
        else if (_preferenceGroup != null) _preferenceButtons[_preferenceGroup].Focus();
    }

    // Keep old entry points and search terms useful after merging pages.
    private bool GoToPreference(string id, bool fromSearch = false)
    {
        string route = id;
        id = route switch
        {
            "History" => "Accounts", "Speed" or "AutoCache" => "Storage",
            "Usage" => "Render", "Keys" => "Startup", "Free" or "Manage" => "Snapshots",
            _ => route
        };
        var group = PreferenceGroups.First(g => g.Pages.Any(p => p.Id == id));
        bool desktop = group.Pages[0].Id == "Layout";
        if (_preferenceId == "Ink" && id != _preferenceId && AppearanceProfile.Hex(Look.LyricsHighlight) &&
            !string.Equals(LyricHex.Text.Trim(), Look.LyricsHighlight, StringComparison.OrdinalIgnoreCase) && !ApplyLyricInput())
        {
            ClearQueryText();
            LyricHex.Focus();
            return false;
        }
        ClearQueryText();
        if (id == _preferenceId)
        {
            if (route != id || fromSearch) PositionPreference(route, true);
            return true;
        }
        RememberPreference();
        CancelHotkeyRecording();
        OutputDevicePopup.IsOpen = LyricsMatchPopup.IsOpen = false;
        CloseQualityMenu();
        FontChooser.Visibility = Visibility.Collapsed;
        if (desktop && DesktopEditorHost.Content == null)
            _desktopReturn = _preferenceId.Length == 0 ? "Games" : _preferenceId;
        if (!desktop) LeaveDesktopEditor();
        _preferenceId = id;
        _lastPreferenceTab[group] = id;
        PaintPreferenceMenu(group);

        bool skin = id is "Theme" or "Background" or "Glass" or "Library" or "Ink" or "Scene";
        SkinBody.Visibility = skin ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll.Visibility = !skin && !desktop ? Visibility.Visible : Visibility.Collapsed;
        DesktopSettingsBack.Visibility = DesktopSettingsBody.Visibility = desktop ? Visibility.Visible : Visibility.Collapsed;
        ShowPreferencePanel(PrefPanels, id);
        ShowPreferencePanel(SkinPanels, id);
        if (!skin && _skinDraft != null) FlushAppearance();
        if (skin)
        {
            _skinPage = id is "Ink" or "Scene" ? "Lyrics" : id;
            _compareOriginal = false;
            if (_skinDraft == null)
            {
                BuildPresetTiles();
                _draftImage = _settings.WallpaperPath;
                _skinDraft = Look;
                BeginAppearanceSession();
            }
            else
            {
                FlushAppearance();
                SyncSkinPages(Look);
            }
        }
        UpdatePreferenceScope();
        if (desktop)
        {
            int section = Array.FindIndex(group.Pages, p => p.Id == id);
            if (DesktopEditorHost.Content is DesktopLyricsEditor editor) editor.Section = section;
            else
            {
                var window = EnsureDesktopLyricsWindow();
                window.ClosePreferences();
                window.FocusEmbeddedPreferences = FocusDesktopEditor;
                LoadDesktopEditor(section);
            }
            UpdateDesktopLyricsToggleVisual();
        }
        else PreparePreferenceCards(CurrentPreferenceScroll);
        switch (id)
        {
            case "Startup": _ = RefreshStartupRegistrationStatusAsync(); break;
            case "Output": _ = RefreshOutputDevicesAsync(); break;
            case "Effects": LoadEffects(); break;
            case "Playlists": RefreshOrderHint(); break;
            case "Storage":
                UpdateFreeListenSettings();
                UpdateSongStorageOptions();
                _ = UpdateSongCacheAsync();
                RefreshLiveDiskCacheLabel();
                break;
            case "Snapshots": UpdateFreeListenSettings(); break;
            case "Render": ShowPresentationStatus(); RefreshProfile(); break;
            case "Hdr": UpdateHdrStatus(); break;
            case "Ink": case "Sweep": case "Timing": SyncSongPreferences(); break;
        }
        SyncPreferenceCache();
        PositionPreference(route, fromSearch);
        return true;
    }

    private void PositionPreference(string route, bool fromSearch)
    {
        int visit = ++_preferenceVisit;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!_isSettingsOpen || visit != _preferenceVisit) return;
            if (PrefRailScroll.ScrollableHeight > 0 && _preferenceGroup is { } group) _preferenceButtons[group].BringIntoView();
            FrameworkElement? section = route switch
            {
                "History" => HistorySection, "Speed" => SpeedSection, "AutoCache" => PlaybackAutoOptions,
                "Usage" => UsageSection, "Keys" => KeysSection, "Free" => FreeListenSettings,
                "Manage" => NeteaseSnapshotCard.IsVisible ? NeteaseSnapshotCard :
                    QqSnapshotCard.IsVisible ? QqSnapshotCard : SnapshotLoginHint,
                _ => null
            };
            var viewer = CurrentPreferenceScroll;
            CancelWheelScroll(viewer);
            double offset = section != null && section.IsVisible
                ? section.TranslatePoint(new Point(0, 0), viewer).Y + viewer.VerticalOffset - 6
                : fromSearch ? 0 : _preferenceOffsets.GetValueOrDefault(_preferenceId);
            viewer.ScrollToVerticalOffset(Math.Max(0, offset));
            SyncUsageMeter();
        });
    }

    private void UpdatePreferenceScope()
    {
        SkinFooter.Visibility = EditingAppearance || HasDraftChanges ? Visibility.Visible : Visibility.Collapsed;
        ResetPageButton.Visibility = CompareSkinButton.Visibility = EditingAppearance ? Visibility.Visible : Visibility.Collapsed;
        ResetPageButton.Content = _preferenceId == "Library" ? "重置全部外观" : "重置本页";
        if (DesktopEditorHost.Content != null) return;
        PanelSubtitle.Text = _preferenceId switch
        {
            "Ink" or "Scene" => "配色与背景需应用，其他更改即时保存",
            "Library" => "选择搭配预览，应用后生效",
            "Theme" or "Background" or "Glass" => "实时预览，应用后保存外观",
            _ when HasDraftChanges => "本页即时保存，外观更改待应用",
            _ => "更改即时保存"
        };
    }

    private void PreferenceLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender == ClassicColorsLink) _preferenceOffsets.Remove("Theme");
        if (sender is Button { Tag: string id }) GoToPreference(sender == ManageSnapshotsLink ? "Manage" : id);
    }

    private void ShowSearchResults(bool searching)
    {
        var results = searching ? Visibility.Visible : Visibility.Collapsed;
        var page = searching ? Visibility.Hidden : Visibility.Visible;
        PrefResultsScroll.Visibility = PrefResultsTitle.Visibility = PrefResultCount.Visibility = results;
        PreferenceViewport.Visibility = page;
        SetTabRow(searching);
        SettingsHeading.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        DesktopSettingsBack.Visibility = !searching && DesktopEditorHost.Content != null
            ? Visibility.Visible : Visibility.Collapsed;
        SkinFooter.Visibility = EditingAppearance || HasDraftChanges ? page : Visibility.Collapsed;
    }

    private void ClearQueryText()
    {
        _clearingSearch = true;
        try { PreferenceSearch.Clear(); }
        finally { _clearingSearch = false; }
        ShowSearchResults(false);
        PrefHint.Visibility = PrefKeyHint.Visibility = Visibility.Visible;
        PrefClear.Visibility = Visibility.Collapsed;
    }

    private void ClearPreferenceQuery(object sender, RoutedEventArgs e)
    {
        ClearQueryText();
        PreferenceSearch.Focus();
    }

    private void PreferenceSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || PrefResults.Children.Count == 0) return;
        if (PrefResults.Children[0] is Button { Tag: string id } && GoToPreference(id, true)) FocusPreference();
        e.Handled = true;
    }

    private void PreferenceSearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (_clearingSearch || PrefResults == null) return;
        string[] words = PreferenceSearch.Text.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        PrefHint.Visibility = PrefKeyHint.Visibility = PreferenceSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PrefClear.Visibility = PreferenceSearch.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        PrefResults.Children.Clear();
        ShowSearchResults(words.Length != 0);
        if (words.Length == 0) return;
        CancelHotkeyRecording();
        PrefResultsScroll.ScrollToTop();
        foreach (var g in PreferenceGroups)
        foreach (var p in g.Pages)
        {
            string index = (g.Title + p.Title + p.Keywords).Replace(" ", "");
            if (!words.All(word => index.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = g.Title + "   ›   " + p.Title, FontWeight = FontWeights.SemiBold });
            var terms = p.Keywords.Split(' ').Where(k => words.Any(w => k.Contains(w, StringComparison.OrdinalIgnoreCase)));
            var detail = new TextBlock { Text = string.Join("   ·   ", terms.DefaultIfEmpty(p.Keywords)), FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0,4,0,0) };
            detail.SetResourceReference(TextBlock.ForegroundProperty, "GlassDetailText");
            text.Children.Add(detail);
            bool Matches(string keywords) => words.Any(word => keywords.Contains(word, StringComparison.OrdinalIgnoreCase));
            string route = p.Id switch
            {
                "Accounts" when Matches(HistoryTerms) => "History",
                "Storage" when Matches(SpeedTerms) => "Speed",
                "Storage" when Matches("普通缓存 普通播放自动缓存") => "AutoCache",
                "Render" when Matches(UsageTerms) => "Usage",
                "Startup" when Matches(KeysTerms) => "Keys",
                _ => p.Id
            };
            var button = new Button { Tag = route, Content = text, Style = (Style)SettingsContent.FindResource("PrefNav"),
                Margin = new Thickness(0,0,0,7), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            button.SetResourceReference(BackgroundProperty, "ThemeSettingsCardBrush");
            AutomationProperties.SetName(button, g.Title + " " + p.Title);
            button.Click += (_, _) => { if (GoToPreference(route, true)) FocusPreference(); };
            PrefResults.Children.Add(button);
        }
        PrefResultCount.Text = $"找到 {PrefResults.Children.Count} 个设置页" +
            (PrefResults.Children.Count == 0 ? "" : "   ·   按 Enter 打开第一项");
        if (PrefResults.Children.Count == 0)
            PrefResults.Children.Add(new TextBlock { Text = "没有匹配的设置，试试更短的关键词。", Margin = new Thickness(12,25,0,0) });
    }

    private void OpenLyricFonts(object sender, RoutedEventArgs e)
    {
        if (!GoToPreference("Fonts")) return;
        _preferenceOffsets["Fonts"] = 0;
        ChooseFont_Click(ChooseLyricsFont, e);
    }

    private void SyncSongPreferences()
    {
        if (PrefSongSweep == null) return;
        _syncingSongPreferences = true;
        try
        {
            PrefSongSweep.IsEnabled = PrefSongTiming.IsEnabled = _lyricTimingTrackKey != null;
            PrefSongSweep.SelectedIndex = SongSweepMode + 1;
            PrefMatch.IsEnabled = _lyricsTarget != null;
            PrefSongLyricTimingValue.Content = FormatLyricOffset(SongLyricSteps);
            PrefTimingTotal.Text = "本曲合计偏移   " + FormatLyricOffset((long)SongLyricSteps + _settings.GlobalLyricOffsetSteps);
            PrefTranslation.IsChecked = _settings.ShowLyricsTranslation;
            PrefRoman.IsChecked = _settings.ShowLyricsRomanization;
            PrefFontSize.Text = _settings.LyricsSizePercent + "%";
            PrefSmaller.IsEnabled = _settings.LyricsSizePercent > MinLyricsSize;
            PrefLarger.IsEnabled = _settings.LyricsSizePercent < MaxLyricsSize;
            PrefFontName.Text = LyricsFontLabel.Text + "   ›";
            SkinLineSample.FontSize = Math.Clamp(21 * _settings.LyricsSizePercent / 100d, 15, 30);
            SkinTranslation.Visibility = _settings.ShowLyricsTranslation ? Visibility.Visible : Visibility.Collapsed;
            SweepControls.IsEnabled = GlobalSweepMode != 2;
        }
        finally { _syncingSongPreferences = false; }
    }

    private void PreferenceSongMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingSettings || _syncingSongPreferences || PrefSongSweep.SelectedIndex < 0) return;
        Button[] choices = [UseDefaultSweep, AutoSweep, RealSweep, LineSweep];
        SongSweep_Click(choices[PrefSongSweep.SelectedIndex], e);
    }

    private void PreferenceSize_Click(object sender, RoutedEventArgs e)
    {
        LyricsSize_Click(sender == PrefLarger ? LyricsSizeUp : LyricsSizeDown, e);
        SyncSongPreferences();
    }

    private void PreferenceLanguage_Click(object sender, RoutedEventArgs e)
    {
        if (sender == PrefTranslation) LyricsTranslationBtn_Click(sender, e);
        else LyricsRomanizationBtn_Click(sender, e);
        SyncSongPreferences();
    }

    private void PreferenceMatch_Click(object sender, RoutedEventArgs e)
    {
        if (_lyricsTarget == null) return;
        LyricsMatch_Click(sender, e);
    }

    private void CuePreference_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingSettings || PrefCue.SelectedIndex < 0) return;
        _settings.WaitForNextLyric = PrefCue.SelectedIndex == 1;
        CancelLyricCue();
        if (_isLyricsViewOpen) UpdateActiveLyric(LyricPlaybackPosition);
        AppSettingsService.SaveAsync(_settings);
    }
}
