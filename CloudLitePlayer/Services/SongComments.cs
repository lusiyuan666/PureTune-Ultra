using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed record SongComment(string Id, string Author, string Text, string Quote, string Time, long Likes)
{
    public string Initial => StringInfo.GetNextTextElement(Author);
    public string Detail => Likes > 0 ? $"{Time}   ·   {Likes:N0} 赞".TrimStart(' ', '·') : Time;
}

internal sealed record SongCommentPage(IReadOnlyList<SongComment> Hot, IReadOnlyList<SongComment> Latest,
    long Total, bool More);

internal sealed class SongComments(QQMusicApiClient qq)
{
    internal const int PageSize = 20;

    // Public reads only. No session cookies, profile, local path or write endpoints.
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
    }) { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    internal async Task<SongCommentPage> ReadAsync(TrackItem song, int page, CancellationToken token)
    {
        if (song.Source is not (MusicSource.QQ or MusicSource.Netease) || page < 0 || page > int.MaxValue / PageSize)
            throw new ArgumentException("无效的评论来源或页码");
        bool isQQ = song.Source == MusicSource.QQ;
        long id = song.Id;
        if (isQQ)
            id = await qq.ResolveSongNumberAsync(song.ExternalId, id == long.MinValue ? 0 : Math.Abs(id), token)
                .ConfigureAwait(false);
        if (id <= 0) throw new InvalidDataException("没有可用的歌曲编号");
        var url = isQQ
            ? $"https://c.y.qq.com/base/fcgi-bin/fcg_global_comment_h5.fcg?format=json&inCharset=utf8&outCharset=utf8&platform=yqq.json&cid=205360772&reqtype=2&biztype=1&topid={id}&cmd=8&needmusiccrit=0&pagenum={page}&pagesize={PageSize}&domain=qq.com&ct=24&cv=10101010"
            : $"https://music.163.com/api/v1/resource/comments/R_SO_4_{id}?limit={PageSize}&offset={page * PageSize}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Referrer = new Uri(isQQ ? "https://y.qq.com/" : "https://music.163.com/");
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(bytes);
        return Parse(doc.RootElement, isQQ, id, page);
    }

    internal static SongCommentPage Parse(JsonElement root, bool qq, long songNumber, int page)
    {
        if (Number(root, "code", -1) != (qq ? 0 : 200) ||
            (qq && Number(root, "topid", songNumber) != songNumber))
            throw new InvalidDataException("平台暂未返回这首歌的评论");
        var latest = qq ? Field(Field(root, "comment"), "commentlist") : Field(root, "comments");
        var hot = qq ? Field(Field(root, "hot_comment"), "commentlist") : Field(root, "hotComments");
        if (latest.ValueKind != JsonValueKind.Array && hot.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("评论数据格式有变化");
        var total = qq ? Number(Field(root, "comment"), "commenttotal") : Number(root, "total");
        bool more = Field(root, qq ? "morecomment" : "more").ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => qq ? Number(root, "morecomment", total > ((long)page + 1) * PageSize ? 1 : 0) == 1
                    : total > ((long)page + 1) * PageSize
        };
        var comments = ReadRows(latest, qq);
        return new(page == 0 ? ReadRows(hot, qq) : [], comments, Math.Max(0, total), more && comments.Count > 0);
    }

    private static List<SongComment> ReadRows(JsonElement rows, bool qq)
    {
        var list = new List<SongComment>();
        if (rows.ValueKind != JsonValueKind.Array) return list;
        var seen = new HashSet<string>();
        foreach (var row in rows.EnumerateArray().Take(PageSize))
        {
            var id = Text(row, qq ? "commentid" : "commentId");
            var author = qq ? Text(row, "nick") : Text(Field(row, "user"), "nickname");
            var content = Text(row, qq ? "rootcommentcontent" : "content");
            string quote = "";
            var replies = Field(row, qq ? "middlecommentcontent" : "beReplied");
            if (replies.ValueKind == JsonValueKind.Array && replies.GetArrayLength() > 0)
            {
                var first = replies[0];
                if (qq && Text(first, "subcommentcontent") is { Length: > 0 } reply)
                {
                    quote = content;
                    content = reply;
                    if (Text(first, "replynick") is { Length: > 0 } name) author = name;
                }
                else if (!qq) quote = Text(first, "content");
            }
            if (content.Length == 0 || (id.Length > 0 && !seen.Add(id))) continue;
            long stamp = Number(row, "time");
            if (!qq) stamp /= 1000;
            string time = stamp is > 0 and < 253402214400
                ? DateTimeOffset.FromUnixTimeSeconds(stamp).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "";
            list.Add(new(id, author.Length == 0 ? "听众" : author, content, quote, time,
                Math.Max(0, Number(row, qq ? "praisenum" : "likedCount"))));
        }
        return list;
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string Text(JsonElement obj, string name)
    {
        var value = Field(obj, name);
        if (value.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)) return "";
        return WebUtility.HtmlDecode(value.ToString()).Replace("\0", "").Trim();
    }

    private static long Number(JsonElement obj, string name, long fallback = 0) =>
        long.TryParse(Text(obj, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : fallback;
}
