using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Owned by the UI dispatcher. A late image must not replace a newer URL or another account.
internal sealed class AccountAvatarLoader
{
    private (MusicSource Source, long Account, string Url)? _displayed;
    private long _request;

    public void Reset()
    {
        _request++;
        _displayed = null;
    }

    public async Task LoadAsync<T>(MusicSource source, long account, string url, Func<string, Task<T?>> fetch,
        Func<bool> current, Action<T?> display) where T : class
    {
        var request = ++_request;
        var key = (source, account, url);
        if (_displayed == key) return;
        if (_displayed is not { } old || old.Source != source || old.Account != account || url.Length == 0)
        {
            _displayed = null;
            display(null);
        }
        if (url.Length == 0) return;

        var image = await fetch(url);
        if (image == null || request != _request || !current()) return;
        _displayed = key;
        display(image);
    }
}
