using System.Buffers.Binary;
using System.Text;
using CloudLitePlayer.Services;

// Synthetic container headers, metadata and blank payloads. No audio decoder or network.
var folder = Directory.CreateTempSubdirectory("PureTune-Tags-");
byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
try
{
    LocalMusicMetadata? Read(string extension, byte[] file)
    {
        string path = Path.Combine(folder.FullName, "sample." + extension);
        File.WriteAllBytes(path, file);
        return LocalMusicMetadataReader.TryRead(path);
    }

    void Check(string ext, byte[] file, string artist = "乙")
    {
        var tags = Read(ext, file);
        Require(tags is { Title: "甲", Album: "丙", DurationMs: 1000 } &&
                tags.Artist == artist && tags.Picture?.SequenceEqual(png) == true, ext);
        Require(Read(ext, file[..20]) == null, "truncated " + ext);
    }

    // RIFF little-endian chunks, including odd-length padding and an embedded ID3v2.3 APIC.
    byte[] info = Chunk("LIST", [.. "INFO"u8, .. Chunk("INAM", "甲"u8.ToArray()),
        .. Chunk("IART", "乙"u8.ToArray()), .. Chunk("IPRD", "丙"u8.ToArray())]);
    byte[] apic = [0, .. "image/png"u8, 0, 3, 0, .. png];
    byte[] id3 = [.. "ID3"u8, 3, 0, 0, .. Be(apic.Length + 10), .. "APIC"u8, .. Be(apic.Length), 0, 0, .. apic];
    byte[] Wave(byte[] tag) => Chunk("RIFF", [.. "WAVE"u8, .. Chunk("fmt ",
        [1, 0, 1, 0, .. Le(8000), .. Le(8000), 1, 0, 8, 0]), .. info,
        .. Chunk("id3 ", tag), .. Chunk("data", new byte[8000])]);
    Check("wav", Wave(id3));
    Require(Read("mp3", id3)?.Picture?.SequenceEqual(png) == true, "MP3 picture unchanged");
    Require(Read("wav", Wave(id3[..20])) is { Title: "甲", Picture: null, DurationMs: 1000 }, "bounded WAV ID3");

    // ISO audio track and iTunes-style title, ensemble, album and artwork.
    byte[] Item(string key, byte[] data) => Box(key, Box("data", [.. new byte[8], .. data]));
    byte[] M4a(string codec)
    {
        byte[] media = Box("mdia", [.. Box("hdlr", [.. new byte[8], .. "soun"u8]),
            .. Box("mdhd", [.. new byte[12], .. Be(48000), .. Be(48000)]),
            .. Box("minf", Box("stbl", Box("stsd", [.. new byte[4], .. Be(1), .. Box(codec, [])])))]);
        byte[] list = Box("ilst", [.. Item("©nam", "甲"u8.ToArray()), .. Item("aART", "合辑"u8.ToArray()),
            .. Item("©ART", "乙"u8.ToArray()), .. Item("©alb", "丙"u8.ToArray()), .. Item("covr", png)]);
        return [.. Box("mdat", [0]), .. Box("moov", [.. Box("trak", media),
            .. Box("udta", Box("meta", [.. new byte[4], .. list]))])];
    }
    Check("m4a", M4a("mp4a"));
    Check("m4a", M4a("alac"));
    Require(Read("m4a", M4a("enca")) == null, "unsupported codec");
    Require(Read("m4a", [.. Be(int.MaxValue), .. "moov"u8, .. new byte[16]]) == null, "invalid atom");

    // Comments are split across Ogg pages. Exercise pre-skip, repeated artists, both picture encodings.
    byte[] picture = [.. Be(3), .. new byte[24], .. Be(png.Length), .. png];
    byte[] Ogg(bool opus, string image)
    {
        byte[] head = opus ? [.. "OpusHead"u8, 1, 2, 56, 1, .. new byte[7]]
            : [1, .. "vorbis"u8, .. new byte[4], 2, .. Le(44100), .. new byte[14]];
        string[] entries = ["Title=甲", "ARTIST=乙", "artist=丁", "ALBUM=丙", new string('X', 200), image];
        byte[] comment = [.. (opus ? "OpusTags"u8.ToArray() : "\x03vorbis"u8.ToArray()), .. Le(0),
            .. Le(entries.Length), .. entries.SelectMany(x => Le(Encoding.UTF8.GetByteCount(x)).Concat(Encoding.UTF8.GetBytes(x)))];
        return [.. Page(0, 2, 0, head), .. Page(1, 0, -1, comment[..255]),
            .. Page(2, 1, 0, comment[255..]), .. Page(3, 4, opus ? 48312 : 44100, [0])];
    }
    Check("ogg", Ogg(false, "COVERART=" + Convert.ToBase64String(png)), "乙 / 丁");
    Check("opus", Ogg(true, "METADATA_BLOCK_PICTURE=" + Convert.ToBase64String(picture)), "乙 / 丁");
    Require(Read("opus", Ogg(true, "COVERART=invalid!")) is { Title: "甲", Picture: null }, "bad picture");
    Console.WriteLine("PASS WAV, M4A (AAC/ALAC), Ogg Vorbis, Opus, MP3 APIC, malformed tags and truncation.");
}
finally
{
    folder.Delete(recursive: true);
}

static void Require(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
}

static byte[] Le(int value) => BitConverter.GetBytes(value);
static byte[] Be(int value) => Le(BinaryPrimitives.ReverseEndianness(value));
static byte[] Box(string type, byte[] payload) => [.. Be(payload.Length + 8), .. Encoding.Latin1.GetBytes(type), .. payload];
static byte[] Chunk(string type, byte[] payload) =>
    [.. Encoding.ASCII.GetBytes(type), .. Le(payload.Length), .. payload, .. new byte[payload.Length & 1]];
static byte[] Page(int sequence, byte flag, long sample, byte[] data) =>
    [.. "OggS"u8, 0, flag, .. BitConverter.GetBytes(sample), .. Le(42), .. Le(sequence), .. Le(0), 1, checked((byte)data.Length), .. data];
