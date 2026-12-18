using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

internal static partial class LocalMusicMetadataReader
{
    private static LocalMusicMetadata ReadAdts(FileStream stream, bool picture)
    {
        int[] rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];
        var result = new LocalMusicMetadata();
        stream.Position = ReadId3(stream, result, picture);
        Span<byte> header = stackalloc byte[7];
        long samples = 0;
        int rate = 0;
        while (stream.Position <= stream.Length - header.Length)
        {
            stream.ReadExactly(header);
            if (header[..3].SequenceEqual("TAG"u8) && stream.Length - stream.Position == 121) break;
            int index = (header[2] >> 2) & 15;
            Require(header[0] == 255 && (header[1] & 0xf6) == 0xf0 && index < rates.Length);
            Require(rate == 0 || rate == rates[index]);
            rate = rates[index];
            int frame = ((header[3] & 3) << 11) | (header[4] << 3) | (header[5] >> 5);
            Require(frame > 7 && frame - 7 <= stream.Length - stream.Position);
            stream.Position += frame - 7;
            samples += 1024 * (1 + (header[6] & 3));
            Require(samples <= 604800L * rate);
        }
        Require(samples >= 2048);
        result.DurationMs = Milliseconds(samples, rate);
        return result;
    }

    private static LocalMusicMetadata ReadAsf(FileStream stream)
    {
        var header = ReadAt(stream, 0, 30);
        Require(new Guid(header.AsSpan(0, 16)) == new Guid("75B22630-668E-11CF-A6D9-00AA0062CE6C"));
        long end = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16));
        Require(end is > 30 and <= MaxTagBytes && end < stream.Length && U32(header, 24) <= 4096);
        var result = new LocalMusicMetadata();
        bool audio = false;
        for (long offset = 30; offset + 24 <= end;)
        {
            var obj = ReadAt(stream, offset, 24);
            var id = new Guid(obj.AsSpan(0, 16));
            long length = BinaryPrimitives.ReadInt64LittleEndian(obj.AsSpan(16));
            Require(length >= 24 && length <= end - offset);
            if (id == new Guid("8CABDCA1-A947-11CF-8EE4-00C00C205365") && length >= 104)
            {
                var times = ReadAt(stream, offset + 64, 24);
                long duration = BinaryPrimitives.ReadInt64LittleEndian(times) / 10000;
                long preroll = BinaryPrimitives.ReadInt64LittleEndian(times.AsSpan(16));
                Require(duration is > 0 and <= 604800000 && preroll >= 0 && preroll < duration);
                result.DurationMs = duration - preroll;
            }
            else if (id == new Guid("B7DC0791-A9B7-11CF-8EE6-00C00C205365") && length >= 40)
                audio |= new Guid(ReadAt(stream, offset + 24, 16)) == new Guid("F8699E40-5B4D-11CF-A8FD-00805F5C442B");
            else if (id == new Guid("75B22633-668E-11CF-A6D9-00AA0062CE6C") && length >= 34)
            {
                var info = ReadAt(stream, offset + 24, (int)length - 24);
                int title = U16(info, 0), artist = U16(info, 2);
                Require(10 + title + artist <= info.Length);
                result.Title = Encoding.Unicode.GetString(info, 10, title).TrimEnd('\0');
                result.Artist = Encoding.Unicode.GetString(info, 10 + title, artist).TrimEnd('\0');
            }
            offset += length;
        }
        Require(audio);
        return result;
    }
}
