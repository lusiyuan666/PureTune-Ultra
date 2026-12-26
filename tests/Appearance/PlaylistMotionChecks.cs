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
    }
}
