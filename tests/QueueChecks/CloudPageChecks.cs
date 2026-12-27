using System.Collections.Specialized;
using CloudLitePlayer;
using CloudLitePlayer.Models;

internal static class CloudPageChecks
{
    internal static void Run()
    {
        static List<TrackItem> Page(int start) => Enumerable.Range(start, 200)
            .Select(i => new TrackItem { Id = i, Name = $"Cloud {i}" }).ToList();

        foreach (bool filtered in new[] { false, true })
        {
            var all = Page(1);
            foreach (var song in all.Take(50)) song.Artists = "Sample";
            var visible = filtered ? all.Take(50).ToList() : all;
            var rows = new MainWindow.CloudTrackRows(all, visible, filtered ? "sample" : null);
            var anchor = rows[42];
            int additions = 0;
            rows.CollectionChanged += (_, change) =>
            {
                if (!rows.Appending || change.Action != NotifyCollectionChangedAction.Add ||
                    change.NewStartingIndex != rows.Count - 1)
                    throw new InvalidOperationException("Cloud append must preserve existing rows and defer locator scans");
                additions++;
            };

            var page = Page(201);
            page[0].Name = "a SAMPLE";
            page[7].Artists = "Sample band";
            page[55].Album = "New sample";
            rows.AppendPage(page);
            if (additions != (filtered ? 3 : 200) || rows.Appending || all.Count != 400 ||
                !rows.SequenceEqual(visible) || !ReferenceEquals(rows[42], anchor) ||
                (filtered && !rows.Skip(50).Select(t => t.Index).SequenceEqual([201, 208, 256])))
                throw new InvalidOperationException("Cloud page must preserve the filter, original indices and full queue");

            rows.AppendPage(Page(401));
            if (additions != (filtered ? 3 : 400) || rows.Appending || all.Count != 600 ||
                all[^1].Index != 600 || !rows.SequenceEqual(visible))
                throw new InvalidOperationException("An unmatched page must extend the queue without resetting filtered rows");
        }
        Console.WriteLine("PASS incremental cloud paging with and without a filter");
    }
}
