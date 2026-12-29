using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

internal static partial class LocalMusicMetadataReader
{
    private readonly record struct Box(string Type, long Start, long End);

    // Walk bounded atom ranges, seeking over mdat instead of reading the audio.
    private static IEnumerable<Box> Children(FileStream file, long start, long end)
    {
        int count = 0;
        while (end - start >= 8)
        {
            Require(++count <= 4096);
            var header = ReadAt(file, start, 8);
            long size = Be32(header, 0);
            int headerSize = 8;
            if (size == 1)
            {
                Require(end - start >= 16);
                size = BinaryPrimitives.ReadInt64BigEndian(ReadAt(file, start + 8, 8));
                headerSize = 16;
            }
            else if (size == 0) size = end - start;
            Require(size >= headerSize && size <= end - start);
            yield return new Box(Encoding.Latin1.GetString(header, 4, 4), start + headerSize, start + size);
            start += size;
        }
    }

    private static LocalMusicMetadata ReadMp4(FileStream file)
    {
        var result = new LocalMusicMetadata();
        var top = Children(file, 0, file.Length).ToArray();
        Require(top.Any(b => b.Type == "mdat" && b.End > b.Start));
        var movie = top.FirstOrDefault(b => b.Type == "moov");
        Require(movie.End != 0);
        var contents = Children(file, movie.Start, movie.End).ToArray();
        foreach (var track in contents.Where(b => b.Type == "trak"))
        {
            var media = Children(file, track.Start, track.End).FirstOrDefault(b => b.Type == "mdia");
            var fields = Children(file, media.Start, media.End).ToArray();
            var handler = fields.FirstOrDefault(b => b.Type == "hdlr");
            if (handler.End - handler.Start < 12 || !Is(ReadAt(file, handler.Start + 8, 4), 0, "soun")) continue;
            var info = fields.FirstOrDefault(b => b.Type == "minf");
            var table = Children(file, info.Start, info.End).FirstOrDefault(b => b.Type == "stbl");
            var codec = Children(file, table.Start, table.End).FirstOrDefault(b => b.Type == "stsd");
            if (!Children(file, codec.Start + 8, codec.End).Any(b => b.Type is "alac" or "mp4a")) continue;
            var timing = fields.FirstOrDefault(b => b.Type == "mdhd");
            Require(timing.End - timing.Start >= 20);
            bool extended = ReadAt(file, timing.Start, 1)[0] == 1;
            int offset = extended ? 20 : 12;
            int length = extended ? 12 : 8;
            Require(timing.End - timing.Start >= offset + length);
            var duration = ReadAt(file, timing.Start + offset, length);
            uint scale = Be32(duration, 0);
            long ticks = extended ? BinaryPrimitives.ReadInt64BigEndian(duration.AsSpan(4)) : Be32(duration, 4);
            Require(scale != 0 && ticks > 0 && ticks != uint.MaxValue);
            result.DurationMs = Milliseconds(ticks, scale);
            Require(result.DurationMs <= TimeSpan.MaxValue.TotalMilliseconds);
            break;
        }
        Require(result.DurationMs > 0);
        try
        {
            foreach (var box in contents)
            {
                if (box.Type == "meta") ReadAppleTags(file, box, result);
                if (box.Type != "udta") continue;
                foreach (var meta in Children(file, box.Start, box.End).Where(b => b.Type == "meta"))
                    ReadAppleTags(file, meta, result);
            }
        }
        catch (InvalidDataException) { } // A damaged optional tag should not hide playable audio.
        return result;
    }

    private static void ReadAppleTags(FileStream file, Box meta, LocalMusicMetadata result)
    {
        var list = Children(file, meta.Start + 4, meta.End).FirstOrDefault(b => b.Type == "ilst");
        long bytesRead = 0;
        foreach (var tag in Children(file, list.Start, list.End))
        {
            if (tag.Type is not ("©nam" or "©ART" or "aART" or "©alb" or "covr")) continue;
            if (tag.Type == "covr" && result.Picture != null) continue;
            var item = Children(file, tag.Start, tag.End).FirstOrDefault(b => b.Type == "data");
            long size = item.End - item.Start - 8;
            if (size <= 0 || size > (tag.Type == "covr" ? MaxTagBytes : 65536)) continue;
            if ((bytesRead += size) > MaxTagBytes + MaxCommentBytes) break;
            var bytes = ReadAt(file, item.Start + 8, (int)size);
            if (tag.Type == "covr") { SetPicture(bytes, true, result); continue; }
            var encoding = Be32(ReadAt(file, item.Start, 4), 0) == 2 ? Encoding.BigEndianUnicode : Encoding.UTF8;
            string text = encoding.GetString(bytes).Trim('\0', '\ufeff', ' ');
            if (text.Length == 0) continue;
            switch (tag.Type)
            {
                case "©nam": result.Title = text; break;
                case "©ART": result.Artist = text; break;
                case "aART":
                    if (result.Artist.Length == 0) result.Artist = text;
                    break;
                case "©alb": result.Album = text; break;
            }
        }
    }
}
