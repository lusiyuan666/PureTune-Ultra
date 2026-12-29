using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

internal static partial class LocalMusicMetadataReader
{
    private static LocalMusicMetadata ReadWave(FileStream stream)
    {
        var header = ReadAt(stream, 0, 12);
        Require(Is(header, 0, "RIFF") && Is(header, 8, "WAVE"));
        long limit = 8L + U32(header, 4);
        Require(limit <= stream.Length && limit >= 12);
        var result = new LocalMusicMetadata();
        long audioBytes = 0;
        uint byteRate = 0;
        long metadataBytes = 0;
        int chunks = 0;
        for (long offset = 12; offset + 8 <= limit;)
        {
            Require(++chunks <= 4096);
            var chunk = ReadAt(stream, offset, 8);
            long size = U32(chunk, 4), start = offset + 8;
            Require(start + size <= limit);
            if (Is(chunk, 0, "fmt "))
            {
                Require(size >= 16);
                var format = ReadAt(stream, start, 16);
                Require(U16(format, 0) != 0 && U16(format, 2) > 0 && U32(format, 4) > 0 && U16(format, 12) > 0);
                byteRate = U32(format, 8);
            }
            else if (Is(chunk, 0, "data")) audioBytes += size;
            else if (Is(chunk, 0, "LIST") && size is >= 4 and <= MaxCommentBytes &&
                     (metadataBytes += size) <= MaxTagBytes)
                ReadWaveInfo(ReadAt(stream, start, (int)size), result);
            else if ((Is(chunk, 0, "id3 ") || Is(chunk, 0, "ID3 ")) && size >= 10 &&
                     (metadataBytes += size) <= MaxTagBytes)
            {
                try { ReadId3(stream, start, size, result); }
                catch (Exception ex) when (ex is InvalidDataException or OverflowException)
                {
                    // A corrupt optional ID3 chunk must not hide the INFO fields or duration.
                }
            }
            offset = start + size + (size & 1);
        }
        Require(byteRate > 0 && audioBytes > 0);
        result.DurationMs = Milliseconds(audioBytes, byteRate);
        return result;
    }

    private static void ReadWaveInfo(byte[] data, LocalMusicMetadata result)
    {
        if (!Is(data, 0, "INFO")) return;
        for (int offset = 4; offset + 8 <= data.Length;)
        {
            uint length = U32(data, offset + 4);
            if (length > data.Length - offset - 8) break;
            var value = Encoding.UTF8.GetString(data, offset + 8, (int)length).TrimEnd('\0').Trim();
            if (Is(data, offset, "INAM")) result.Title = value;
            else if (Is(data, offset, "IART")) result.Artist = value;
            else if (Is(data, offset, "IPRD")) result.Album = value;
            offset += 8 + (int)length + ((int)length & 1);
        }
    }

    private static LocalMusicMetadata ReadOgg(FileStream stream)
    {
        var result = new LocalMusicMetadata();
        long offset = 0;
        uint serial = 0, sampleRate = 0, preSkip = 0;
        using var packet = new MemoryStream();
        int packetIndex = 0, pages = 0;
        bool opus = false;
        while (offset < stream.Length && offset < MaxTagBytes && packetIndex < 2)
        {
            Require(++pages <= 4096);
            var page = ReadAt(stream, offset, 27);
            Require(Is(page, 0, "OggS") && page[4] == 0);
            if (offset == 0) serial = U32(page, 14);
            Require(U32(page, 14) == serial);
            var lacing = ReadAt(stream, offset + 27, page[26]);
            int bodyLength = lacing.Sum(b => (int)b);
            var body = ReadAt(stream, offset + 27 + lacing.Length, bodyLength);
            int bodyOffset = 0;
            foreach (var length in lacing)
            {
                Require(packet.Length + length <= MaxTagBytes);
                packet.Write(body, bodyOffset, length);
                bodyOffset += length;
                if (length == 255) continue;
                var data = packet.ToArray();
                if (packetIndex == 0 && data.Length >= 19 && Is(data, 0, "OpusHead"))
                {
                    Require(data[8] < 16 && data[9] > 0);
                    opus = true;
                    sampleRate = 48000;
                    preSkip = U16(data, 10);
                }
                else if (packetIndex == 1 && opus && data.Length >= 8 && Is(data, 0, "OpusTags"))
                    ReadVorbisComments(data, 8, result, picture: true);
                else if (packetIndex == 0)
                {
                    Require(data.Length >= 30 && data[0] == 1 && Is(data, 1, "vorbis") && U32(data, 7) == 0 && data[11] > 0);
                    sampleRate = U32(data, 12);
                }
                else if (packetIndex == 1 && !opus && data.Length >= 7 && data[0] == 3 && Is(data, 1, "vorbis"))
                    ReadVorbisComments(data, 7, result, picture: true);
                packet.SetLength(0);
                packetIndex++;
                if (packetIndex >= 2) break;
            }
            offset += 27 + lacing.Length + bodyLength;
        }
        Require(sampleRate > 0);
        int tailLength = (int)Math.Min(stream.Length, 128 * 1024);
        var tail = ReadAt(stream, stream.Length - tailLength, tailLength);
        long lastGranule = -1;
        for (int i = 0; i + 27 <= tail.Length; i++)
        {
            if (!Is(tail, i, "OggS") || tail[i + 4] != 0 || U32(tail, i + 14) != serial) continue;
            int segmentCount = tail[i + 26], end = i + 27 + segmentCount;
            if (end > tail.Length) continue;
            for (int j = 0; j < segmentCount; j++) end += tail[i + 27 + j];
            if (end > tail.Length) continue;
            long granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 6));
            if (granule >= 0) lastGranule = granule;
            i = end - 1;
        }
        // The last page can belong to another chained stream. Let the player's probe
        // supply the duration if our logical stream is absent from the bounded tail.
        if (lastGranule <= preSkip) return result;
        result.DurationMs = Milliseconds(lastGranule - preSkip, sampleRate);
        Require(result.DurationMs <= TimeSpan.MaxValue.TotalMilliseconds);
        return result;
    }

    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
}
