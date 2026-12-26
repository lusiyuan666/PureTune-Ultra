using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private void CheckPlaylistMotion(Action<int> pump)
    {
        var first = new TrackItem { Id = 851, Name = "Previous" };
        var cached = new TrackItem { Id = 852, Name = "Cached" };
        var live = new TrackItem { Id = 853, Name = "Updated" };
        _activeViewKey = "pl_851";
        ShowTrackView("First", "");
        ReplaceCurrentTracks([first], animateReveal: true);
        PlaylistFilterBox.Text = "Previous";
        pump(35);

        _activeViewKey = "pl_852";
        ShowTrackView("Second", "");
        AssertLook(TracksListBox.Items.Count == 0 && _allTracksInView.Count == 0 && _currentTracks.Count == 0,
            "old songs still actionable during playlist lookup");
        bool animated = SystemParameters.ClientAreaAnimation && !PlaybackVisualsSuspended;
        bool headingMoved = false, rowsMoved = false, stable = true;
        void Observe(object? sender, EventArgs e)
        {
            headingMoved |= HeroInfoTravel.Y is > .1 and < 12;
            rowsMoved |= TracksListTranslate.Y is > .1 and < 18;
            stable &= MainContentContainer.Opacity == 1 && ContentSwitchTranslate.Y == 0 &&
                TrackListView.Opacity == 1 && LocalListTravel.Y == 0 &&
                HeroInfoTravel.Y is >= 0 and <= 12 && TracksListTranslate.Y is >= 0 and <= 18;
        }

        CompositionTarget.Rendering += Observe;
        try
        {
            ReplaceCurrentTracks([cached], animateReveal: true);
            pump(180);
            double offset = TracksListTranslate.Y, alpha = TracksListBox.Opacity;
            ReplaceCurrentTracks([cached, live], backgroundRefresh: true);
            AssertLook(TracksListTranslate.Y == offset && TracksListBox.Opacity == alpha,
                "background validation interrupted the cached reveal");
            pump(485);
        }
        finally { CompositionTarget.Rendering -= Observe; }

        AssertLook(stable && (!animated || (headingMoved && rowsMoved)), "playlist title and song list motion");
        AssertLook(TracksListBox.Items.Count == 2 && TracksListTranslate.Y == 0 && TracksListBox.Opacity == 1 &&
            HeroInfoTravel.Y == 0 && HeroInfo.Opacity == 1, "stale search filter or unfinished playlist reveal");

        _activeViewKey = "pl_853";
        ShowTrackView("Cold", "");
        BeginTrackListSkeleton();
        pump(65);
        ReplaceCurrentTracks([live], animateReveal: true);
        pump(625);
        AssertLook(!_skeletonActive && TracksListBox.IsHitTestVisible && TracksListBox.Opacity == 1 &&
            TracksListTranslate.Y == 0 && ReferenceEquals(TracksListBox.Items[0], live), "cold playlist remained hidden");

        _activeViewKey = "pl_854";
        ShowTrackView("Loading", "");
        BeginTrackListSkeleton();
        _playlistLoadingGen = BeginLoading();
        pump(40);
        _activeViewKey = "pl_855";
        ShowTrackView("Retarget", "");
        ReplaceCurrentTracks([first], animateReveal: true);
        pump(65);
        _activeViewKey = "daily_recommend";
        AssertLook(!_skeletonActive && _playlistLoadingGen == 0 && TracksListTranslate.Y == 0 &&
            HeroInfoTravel.Y == 0 && TracksListBox.Opacity == 1 && HeroInfo.Opacity == 1, "playlist motion after navigation");
        pump(240);
        AssertLook(LoadingOverlay.Visibility == Visibility.Collapsed, "old playlist spinner survived navigation");
        var normalCache = VirtualizingPanel.GetCacheLength(TracksListBox);
        List<TrackItem> Samples(int start) => Enumerable.Range(start, 100)
            .Select(id => new TrackItem { Id = id, Name = $"Song {id}", Artists = $"Artist {id}" }).ToList();
        _activeViewKey = "pl_856";
        ShowTrackView("Warm A", "");
        ReplaceCurrentTracks(Samples(1000), animateReveal: true);
        pump(350);
        var previousRows = Enumerable.Range(0, 100)
            .Select(i => TracksListBox.ItemContainerGenerator.ContainerFromIndex(i)).OfType<ListBoxItem>().ToHashSet();
        AssertLook(previousRows.Count > 1, "no realized rows in playlist fixture");
        TracksListBox.SelectedIndex = 0;
        _activeViewKey = "pl_857";
        ShowTrackView("Warm B", "");
        AssertLook(TracksListBox.Items.Count == 0 && TracksListBox.SelectedItem == null &&
            _currentTracks.Count == 0, "old selection accessible during switch");
        var nextSongs = Samples(2000);
        ReplaceCurrentTracks(nextSongs, animateReveal: true);
        UpdateLayout();
        var head = TracksListBox.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
        AssertLook(head != null && previousRows.Contains(head) && !head.IsSelected &&
            ReferenceEquals(head.DataContext, nextSongs[0]) && ReferenceEquals(head.Content, nextSongs[0]),
            "playlist reuse lost container, binding or selection isolation");
        AssertLook(VirtualizingPanel.GetCacheLength(TracksListBox).CacheAfterViewport < normalCache.CacheAfterViewport,
            "full offscreen row cache rebuilt during reveal");
        pump(50);
        var artist = (TextBlock)TracksListBox.ItemTemplate.FindName("RowArtists", FindDescendant<ContentPresenter>(head!)!);
        AssertLook(artist.Text == nextSongs[0].Artists && Equals(artist.ToolTip, nextSongs[0].Artists),
            "artist from the previous playlist survived row reuse");
        AssertLook(ReferenceEquals(artist.Inlines.FirstInline?.Tag, nextSongs[0].ArtistList[0]),
            "recycled artist hyperlink retained a previous target");
        var panel = FindDescendant<Helpers.TrackScrollPanel>(TracksListBox)!;
        var viewer = panel.ScrollOwner!;
        var initialCache = VirtualizingPanel.GetCacheLength(TracksListBox);
        AddWheelScroll(viewer, 110.4, false);
        pump(105);
        AssertLook(panel.DisplayedOffset > 0 && panel.DisplayedOffset < 111 &&
            VirtualizingPanel.GetCacheLength(TracksListBox) == initialCache,
            "playlist cache expanded during the first wheel impulse");
        pump(480);
        AssertLook(!_globalSmoothScrolls.ContainsKey(viewer) &&
            VirtualizingPanel.GetCacheLength(TracksListBox) == normalCache,
            "playlist cache did not recover after wheel motion");
        TracksListBox.ScrollIntoView(nextSongs[75]);
        pump(380);
        AssertLook(VirtualizingPanel.GetCacheLength(TracksListBox) == normalCache &&
            TracksListBox.Items.Cast<TrackItem>().SequenceEqual(nextSongs) &&
            TracksListBox.ItemContainerGenerator.ContainerFromIndex(75) is ListBoxItem scrolled &&
            ReferenceEquals(scrolled.DataContext, nextSongs[75]), "playlist cache, scroll position or song order not restored");
        AddWheelScroll(viewer, -220.8, false);
        AssertLook(_globalSmoothScrolls.ContainsKey(viewer), "missing pending wheel motion");
        _activeViewKey = "pl_858";
        ShowTrackView("Interrupt", "");
        AssertLook(!_globalSmoothScrolls.ContainsKey(viewer), "previous playlist inertia survived switch");
        ReplaceCurrentTracks([live], animateReveal: true);
        _activeViewKey = "daily_recommend";
        AssertLook(VirtualizingPanel.GetCacheLength(TracksListBox) == normalCache,
            "playlist prefetch policy leaked into the next page");
        Console.WriteLine("PASS playlist motion, warm row reuse, selection isolation, cache restoration and rapid navigation");

        // Search first removes the source, then awaits the songs and artists.
        // Rapid queries must keep the empty pane inert and stop reusing on timeout.
        TracksListBox.ReplaceTracks(Samples(2500));
        TracksListBox.UpdateLayout();
        pump(120);
        HashSet<ListBoxItem> SearchContainers() => Enumerable.Range(0, TracksListBox.Items.Count)
            .Select(i => TracksListBox.ItemContainerGenerator.ContainerFromIndex(i)).OfType<ListBoxItem>().ToHashSet();
        var searchRows = SearchContainers();
        TracksListBox.SelectedIndex = 1;
        TracksListBox.PreparePlaylistSwitch(waitForResults: true);
        pump(60);
        TracksListBox.PreparePlaylistSwitch(waitForResults: true);
        pump(60);
        AssertLook(TracksListBox.Items.Count == 0 && TracksListBox.SelectedIndex == -1 &&
            VirtualizingPanel.GetCacheLength(TracksListBox) == normalCache, "pending search retained selection or altered cache");
        TracksListBox.ReplaceTracks(Samples(2600));
        TracksListBox.UpdateLayout();
        AssertLook(SearchContainers().Overlaps(searchRows), "fast search discarded all cleared containers");
        pump(120);
        searchRows = SearchContainers();
        TracksListBox.PreparePlaylistSwitch(waitForResults: true);
        pump(585);
        TracksListBox.ReplaceTracks(Samples(2700));
        TracksListBox.UpdateLayout();
        AssertLook(!SearchContainers().Overlaps(searchRows), "old search retained containers beyond timeout");

        // Both tabs share one viewer. A second click can preempt Loaded,
        // while VerticalOffset still belongs to the tab we just left.
        var oldSource = _settings.ActiveSource;
        var oldNav = _currentNavAction;
        var net = Samples(2800);
        var qq = Samples(2900);
        _lastResults[MusicSource.Netease] = (net, []);
        _lastResults[MusicSource.QQ] = (qq, []);
        void SwitchTo(MusicSource platform)
        {
            _settings.ActiveSource = platform; // never request secondary-account likes
            var search = ExecuteSearchKeywordAsync("cached", platform, switching: true);
            AssertLook(search.IsCompletedSuccessfully, "cached search unexpectedly blocked");
        }
        SwitchTo(MusicSource.Netease);
        pump(220);
        viewer.ScrollToVerticalOffset(533);
        pump(180);
        SwitchTo(MusicSource.QQ);
        pump(220);
        viewer.ScrollToVerticalOffset(198);
        pump(180);
        AssertLook(Math.Abs(viewer.VerticalOffset - 198) < 1, "second search tab scroll");
        SwitchTo(MusicSource.Netease);
        SwitchTo(MusicSource.QQ);
        SwitchTo(MusicSource.Netease);
        pump(350);
        AssertLook(Math.Abs(viewer.VerticalOffset - 533) < 1 && ReferenceEquals(TracksListBox.Items[0], net[0]),
            $"quick search switch overwrote first offset with {viewer.VerticalOffset}");
        SwitchTo(MusicSource.QQ);
        pump(280);
        AssertLook(Math.Abs(viewer.VerticalOffset - 198) < 1 && ReferenceEquals(TracksListBox.Items[0], qq[0]),
            "quick search switch overwrote second offset");
        _settings.ActiveSource = oldSource;
        _currentNavAction = oldNav;
        _searchKeyword = "";
        _lastResults.Clear();
        _searchOffsets.Clear();
        _activeViewKey = "daily_recommend";
        ShowTrackView("List", "");
        pump(350);
        Console.WriteLine("PASS independent cached search positions on immediate tab reversal");

        // Keep the entire source available to the keyboard and scrollbar while
        // tall displays are still building their first few rows.
        var songs = Samples(3000);
        TracksListBox.ReplaceTracks(songs);
        TracksListBox.StageViewport(1000);
        viewer.ScrollToTop();
        UpdateLayout();
        AssertLook(TracksListBox.Items.Count == songs.Count, "staging truncated ItemsSource");
        viewer.ScrollToVerticalOffset(480);
        pump(130);
        double height = panel.ViewportHeight;
        AssertLook(panel.DisplayedOffset >= 479 && height > 0 &&
            Math.Abs(height - panel.ActualHeight + panel.PlayerInset) < 2,
            "scroll failed to restore the entire viewport");
        // Check both sides of a layout rebase. Rendering must cover the
        // viewport even when the direction changes before the next tick.
        double step = Math.Min(105, height * .24);
        foreach (double delta in new[] { step, step * 1.5, step * .5, -step, -step * 1.5, 0 })
        {
            double offset = 480 + delta;
            panel.Display(offset, settle: false);
            UpdateLayout();
            double covered = 0;
            foreach (var row in panel.Children.OfType<ListBoxItem>().Where(r => r.IsVisible)
                .OrderBy(r => r.TransformToAncestor(panel).Transform(new Point()).Y))
            {
                if (TracksListBox.ItemContainerGenerator.IndexFromContainer(row) < 0) continue;
                double top = row.TransformToAncestor(panel).Transform(new Point()).Y;
                AssertLook(top <= covered + 1, $"wheel left a gap at {covered} (next row at {top})");
                covered = Math.Max(covered, top + row.ActualHeight);
                if (covered >= height - 1) break;
            }
            AssertLook(covered >= height - 1 && Math.Abs(panel.DisplayedOffset - offset) < 1,
                $"wheel viewport {covered}/{height} at {panel.DisplayedOffset}/{offset}");
        }
        panel.Stop();
        UpdateLayout();
        bool collapsed = _isSidebarCollapsed;
        var originalMode = ScrollViewer.GetVerticalScrollBarVisibility(TracksListBox);
        var previousWidth = TracksListBox.ActualWidth;
        SetSidebarCollapsed(!collapsed, animate: true);
        pump(115);
        SetSidebarCollapsed(collapsed, animate: true);
        pump(535);
        UpdateLayout();
        AssertLook(!_isSidebarAnimating && !_reservedTrackScrollBar && _resizingCells.Count == 0 &&
            ScrollViewer.GetVerticalScrollBarVisibility(TracksListBox) == originalMode &&
            Math.Abs(previousWidth - TracksListBox.ActualWidth) < 1.1, "sidebar reversal left an intermediate track layout");
        SetSidebarCollapsed(!collapsed, animate: true);
        pump(75);
        SetSidebarCollapsed(collapsed, animate: false);
        UpdateLayout();
        AssertLook(!_isSidebarAnimating && !_reservedTrackScrollBar && _resizingCells.Count == 0 &&
            ScrollViewer.GetVerticalScrollBarVisibility(TracksListBox) == originalMode, "instant sidebar reset retained a scrollbar");
        TracksListBox.StageViewport(1000);
        TracksListBox.ReplaceTracks(new[] { live });
        AssertLook(TracksListBox.TakeRevealDeadline() == 0, "filter inherited an old reveal");
        pump(95);
        AssertLook(TracksListBox.Items.Count == 1 && TracksListBox.Items[0] == live &&
            panel.DisplayedOffset == 0, "short filter retained a stale scroll offset");

        // The same display names can be links to different artists.
        var credits = new TextBlock();
        var a = new TrackItem { ArtistList = [new() { Name = "A", Id = 11 }, new() { Name = "B", Id = 12 }] };
        var b = new TrackItem { ArtistList = [new() { Name = "A", Id = 21 }, new() { Name = "C", Id = 22 }] };
        SetArtistNames(credits, a);
        var firstLink = credits.Inlines.FirstInline;
        SetArtistNames(credits, b);
        string Names() => string.Concat(credits.Inlines.OfType<System.Windows.Documents.Run>().Select(run => run.Text));
        AssertLook(firstLink == credits.Inlines.FirstInline && Names() == "A / C" &&
            ReferenceEquals(firstLink?.Tag, b.ArtistList[0]) &&
            ReferenceEquals(credits.Inlines.LastInline?.Tag, b.ArtistList[1]), "stale collaborator links");
        SetArtistNames(credits, new TrackItem { ArtistList = [new() { Name = " " }, new() { Name = "D" }] });
        AssertLook(Names() == "D" && credits.Inlines.Count == 1, "skipped artist left a separator");
        SetArtistNames(credits, null);
        AssertLook(credits.Inlines.Count == 0, "links survived an empty DataContext");

        var label = new TextBlock { Text = new string('W', 26), TextTrimming = TextTrimming.CharacterEllipsis };
        var cell = new Helpers.TrackTextSlot { Child = label };
        double MeasureCell(double width)
        {
            cell.Measure(new Size(width, 32));
            cell.Arrange(new Rect(0, 0, width, 32));
            return label.ActualWidth;
        }
        double natural = MeasureCell(900);
        AssertLook(natural > 100 && natural < 890 && MeasureCell(90) <= 90.1 &&
            Math.Abs(MeasureCell(710) - natural) < 1, "trimmed text failed to expand");
        cell.Width = 710;
        cell.Height = 32;
        cell.Opacity = 0;
        RootGrid.Children.Add(cell);
        try
        {
            UpdateLayout();
            label.Text = "A";
            UpdateLayout();
            AssertLook(label.ActualWidth < 40, "changing a cell kept the old width");
        }
        finally { RootGrid.Children.Remove(cell); }

        // Loading a cover at 150% sends Image.DpiChanged through the window.
        // It must not rebuild the shared resource or touch other controls.
        var brush = Resources["ScreenDither"];
        var cover = new Image { Width = 1, Height = 1, Source = ((ImageBrush)brush).ImageSource };
        RootGrid.Children.Add(cover);
        try
        {
            UpdateLayout();
            AssertLook(ReferenceEquals(brush, Resources["ScreenDither"]), "cover invalidated window dither");
        }
        finally { RootGrid.Children.Remove(cover); }
        var bars = new Helpers.PlaybackBars { Fill = Brushes.Red, Playing = true, HorizontalAlignment = HorizontalAlignment.Left };
        RootGrid.Children.Add(bars);
        try
        {
            UpdateLayout();
            var initial = bars.DesiredSize;
            pump(130);
            bars.Playing = false;
            UpdateLayout();
            AssertLook(initial == bars.DesiredSize && Math.Abs(initial.Width - 12.4) < 1 &&
                Math.Abs(initial.Height - 13) < 1, "playback bars changed the row size");
        }
        finally { RootGrid.Children.Remove(bars); }
        Console.WriteLine("PASS scroll during reveal, filter reset, collaborator links, cell trim, cover DPI and playback bars");
    }
}
