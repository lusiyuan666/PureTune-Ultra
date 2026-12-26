using System.Windows;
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
        Console.WriteLine("PASS playlist motion, cached validation, cold load, filter cancellation and rapid navigation");
    }
}
