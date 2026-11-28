using System.Text;
using Denon.App.Core.Media;
using Xunit;

namespace Denon.App.Core.Tests;

/// <summary>
/// The audio tag reader for Ogg Vorbis, Opus, WAV, WMA and raw AAC, and the gapless MP3 length from the LAME tag.
/// The files in Fixtures/Audio are half a second of a sine tone made with FFmpeg 8 (see the README there); the edge
/// cases are built in code.
/// </summary>
public sealed class AudioTagReaderFormatTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D, 0x49, 0x48, 0x44, 0x52, 1, 2, 3, 4];

    // ---------------------------------------------------------------- files made with FFmpeg

    [Theory]
    [InlineData("tiny.ogg")]
    [InlineData("tiny.opus")]
    [InlineData("tiny.wma")]
    public void FfmpegFile_GivesTheTagsAndTheExactLength(string name)
    {
        var tags = AudioTagReader.Read(FixturePath(name));

        Assert.Equal("Tëst Title", tags.Title);
        Assert.Equal("Test Artist", tags.Artist);
        Assert.Equal("Test Album", tags.Album);
        Assert.Equal(3, tags.TrackNumber);
        Assert.Equal(2, tags.DiscNumber);
        Assert.Equal(0.5, tags.Duration!.Value.TotalSeconds, precision: 6); // Opus: the 312 pre-skip samples are not counted
        Assert.Null(tags.CoverArt);
    }

    [Fact]
    public void FfmpegWav_ReadsListInfoAndTheDataLength()
    {
        var tags = AudioTagReader.Read(FixturePath("tiny.wav"));

        Assert.Equal("Tëst Title", tags.Title); // FFmpeg writes UTF-8
        Assert.Equal("Test Artist", tags.Artist);
        Assert.Equal("Test Album", tags.Album);
        Assert.Equal(3, tags.TrackNumber); // IPRT
        Assert.Equal(TimeSpan.FromSeconds(0.1), tags.Duration);
    }

    [Fact]
    public void FfmpegAac_CountsTheAdtsFrames()
    {
        var tags = AudioTagReader.Read(FixturePath("tiny.aac"));

        // 5 frames of 1024 samples at 8 kHz. Raw AAC has no encoder delay field, so the priming frame is counted.
        Assert.Equal(5 * 1024 / 8000.0, tags.Duration!.Value.TotalSeconds, precision: 6);
        Assert.Null(tags.Title);
    }

    [Fact]
    public void FfmpegMp3_SubtractsTheEncoderDelayAndPaddingFromTheLameTag()
    {
        var tags = AudioTagReader.Read(FixturePath("tiny.mp3"));

        // 22 frames of 576 samples at 22.05 kHz is 0.575 s; less 576 delay and 1071 padding samples it is 0.5 s.
        Assert.Equal(0.5, tags.Duration!.Value.TotalSeconds, precision: 6);
        Assert.Equal("Tëst Title", tags.Title);
        Assert.Equal(2, tags.DiscNumber); // TPOS
    }

    // ---------------------------------------------------------------- Ogg built in code

    private static byte[] OggVorbisFile(bool withTrailingContinuationPage = true)
    {
        var identification = Concat([1], Ascii("vorbis"), Le32(0), [2], Le32(44100), new byte[12], [0xB8, 1]);
        var comments = Concat(
            [3], Ascii("vorbis"),
            VorbisComments(
                "TITLE=Ogg Titel", "ARTIST=Ogg Artist", "ALBUM=Ogg Album", "TRACKNUMBER=7", "DISCNUMBER=1/2",
                "METADATA_BLOCK_PICTURE=" + Convert.ToBase64String(FlacPicture(3, "image/png", Png)),
                "COMMENT=" + new string('x', 400)), // the packet is longer than one page here
            [1]);
        var setup = Concat([5], Ascii("vorbis"), new byte[20]);
        var pages = new List<byte[]>
        {
            OggPage(0x02, 0, 1, Lacing(identification.Length), identification),
        };

        // The comment packet over two pages: the first ends inside it (granule -1), the second ends it and the setup packet.
        pages.Add(OggPage(0, -1, 1, [255, 255], comments[..510]));
        var rest = comments[510..];
        pages.Add(OggPage(0x01, 0, 1, [.. Lacing(rest.Length), .. Lacing(setup.Length)], Concat(rest, setup)));
        pages.Add(OggPage(0, 4410, 99, Lacing(30), new byte[30])); // another stream in the file
        pages.Add(OggPage(0, 88200, 1, Lacing(100), new byte[100])); // 2 s at 44.1 kHz
        if (withTrailingContinuationPage)
        {
            pages.Add(OggPage(0, -1, 1, [255], new byte[255])); // no packet ends here: not a length
        }

        return Concat([.. pages]);
    }

    [Fact]
    public void OggVorbis_ReadsCommentsOverTwoPagesThePictureAndTheLastGranule()
    {
        var tags = Read(OggVorbisFile());

        Assert.Equal("Ogg Titel", tags.Title);
        Assert.Equal("Ogg Artist", tags.Artist);
        Assert.Equal("Ogg Album", tags.Album);
        Assert.Equal(7, tags.TrackNumber);
        Assert.Equal(1, tags.DiscNumber);
        Assert.Equal(TimeSpan.FromSeconds(2), tags.Duration);
        Assert.NotNull(tags.CoverArt);
        Assert.Equal("image/png", tags.CoverArt.MimeType);
        Assert.Equal(Png, tags.CoverArt.Data.ToArray());
    }

    [Fact]
    public void OggVorbis_WithoutCoverArt_KeepsTheText()
    {
        var tags = Read(OggVorbisFile(withTrailingContinuationPage: false), includeCoverArt: false);

        Assert.Equal("Ogg Titel", tags.Title);
        Assert.Equal(TimeSpan.FromSeconds(2), tags.Duration);
        Assert.Null(tags.CoverArt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ogg_LargeCoverBeforeTheNumbers_KeepsTheCommentsAfterIt(bool includeCoverArt)
    {
        // A 1.5 MB cover over many pages, before the track and disc numbers (as some taggers write it).
        var image = new byte[1_500_000];
        Png.CopyTo(image, 0);
        var head = Concat(Ascii("OpusHead"), [1, 2], Le16(312), Le32(48000), [0, 0, 0]);
        var comments = Concat(
            Ascii("OpusTags"),
            VorbisComments(
                "TITLE=Big Cover",
                "METADATA_BLOCK_PICTURE=" + Convert.ToBase64String(FlacPicture(3, "image/png", image)),
                "TRACKNUMBER=4",
                "DISCNUMBER=2"));
        var file = Concat(OggStream(7, head, comments), OggPage(0x04, 48000 + 312, 7, Lacing(10), new byte[10]));

        var tags = Read(file, includeCoverArt);

        Assert.Equal("Big Cover", tags.Title);
        Assert.Equal(4, tags.TrackNumber);
        Assert.Equal(2, tags.DiscNumber);
        Assert.Equal(TimeSpan.FromSeconds(1), tags.Duration);
        Assert.Equal(includeCoverArt ? image.Length : 0, tags.CoverArt?.Data.Length ?? 0);
    }

    [Fact]
    public void Ogg_OtherCodec_GivesNoFields()
    {
        var flacHead = Concat([0x7F], Ascii("FLAC"), new byte[20]);
        var file = Concat(OggPage(0x02, 0, 5, Lacing(flacHead.Length), flacHead), OggPage(0x04, 1000, 5, Lacing(4), new byte[4]));

        Assert.Equal(AudioTags.Empty, Read(file));
    }

    // ---------------------------------------------------------------- WAV built in code

    private static byte[] WavFile(byte[][] chunks, string riff = "RIFF")
    {
        var body = Concat([Ascii("WAVE"), .. chunks]);
        return Concat(Ascii(riff), Le32(riff == "RIFF" ? body.Length : -1), body);
    }

    private static byte[] Chunk(string id, byte[] data) =>
        Concat(Ascii(id), Le32(data.Length), data, data.Length % 2 == 1 ? [0] : []);

    private static byte[] PcmFormat(int sampleRate, int channels, int bitsPerSample, int formatTag = 1) =>
        Concat(
            [(byte)formatTag, (byte)(formatTag >> 8), (byte)channels, 0], Le32(sampleRate),
            Le32(sampleRate * channels * bitsPerSample / 8), [(byte)(channels * bitsPerSample / 8), 0, (byte)bitsPerSample, 0]);

    [Fact]
    public void Wav_Id3ChunkAfterTheData_WinsOverListInfo()
    {
        var info = Chunk("LIST", Concat(
            Ascii("INFO"),
            Chunk("INAM", Concat(Encoding.Latin1.GetBytes("Info Ærø"), [0])), // Latin-1, odd length with a pad byte
            Chunk("IART", Concat(Ascii("Info Artist"), [0])),
            Chunk("ITRK", Concat(Ascii("4"), [0]))));
        var id3 = Chunk("id3 ", Concat(
            Ascii("ID3"), [3, 0, 0], Syncsafe(25),
            Id3Frame23("TIT2", Concat([0], Ascii("Id3 Title"))),
            new byte[5]));
        var file = WavFile([Chunk("fmt ", PcmFormat(44100, 2, 16)), info, Chunk("data", new byte[44100 * 4 / 10]), id3]);

        var tags = Read(file);

        Assert.Equal("Id3 Title", tags.Title);
        Assert.Equal("Info Artist", tags.Artist);
        Assert.Equal(4, tags.TrackNumber);
        Assert.Equal(TimeSpan.FromSeconds(0.1), tags.Duration);

        var infoOnly = Read(WavFile([Chunk("fmt ", PcmFormat(44100, 2, 16)), info, Chunk("data", new byte[4])]));
        Assert.Equal("Info Ærø", infoOnly.Title);
    }

    [Fact]
    public void Rf64_TakesTheDataSizeFromDs64()
    {
        var ds64 = Chunk("ds64", Concat(Le64(0), Le64(16000), Le64(16000), Le32(0)));
        var data = Concat(Ascii("data"), Le32(-1), new byte[16000]);
        var file = WavFile([ds64, Chunk("fmt ", PcmFormat(8000, 1, 8)), data], riff: "RF64");

        Assert.Equal(TimeSpan.FromSeconds(2), Read(file).Duration);
    }

    [Fact]
    public void Wav_CompressedFormat_UsesTheFactSampleCount()
    {
        var file = WavFile([Chunk("fmt ", PcmFormat(8000, 1, 4, formatTag: 0x11)), Chunk("fact", Le32(12000)), Chunk("data", new byte[100])]);

        Assert.Equal(TimeSpan.FromSeconds(1.5), Read(file).Duration);
    }

    // ---------------------------------------------------------------- WMA built in code

    private static readonly byte[] AsfHeader = [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];
    private static readonly byte[] AsfFileProperties = [0xA1, 0xDC, 0xAB, 0x8C, 0x47, 0xA9, 0xCF, 0x11, 0x8E, 0xE4, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65];
    private static readonly byte[] AsfContentDescription = [0x33, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];
    private static readonly byte[] AsfExtendedContentDescription = [0x40, 0xA4, 0xD0, 0xD2, 0x07, 0xE3, 0xD2, 0x11, 0x97, 0xF0, 0x00, 0xA0, 0xC9, 0x5E, 0xA8, 0x50];

    private static byte[] AsfObject(byte[] guid, byte[] data) => Concat(guid, Le64(24 + data.Length), data);

    private static byte[] Utf16Z(string text) => Concat(Encoding.Unicode.GetBytes(text), [0, 0]);

    private static byte[] AsfDescriptor(string name, int type, byte[] value) =>
        Concat(Le16(Utf16Z(name).Length), Utf16Z(name), Le16(type), Le16(value.Length), value);

    private static byte[] WmaFile()
    {
        var fileProperties = AsfObject(AsfFileProperties, Concat(
            new byte[16], Le64(0), Le64(0), Le64(1),
            Le64(4 * 10_000_000L + 3_000 * 10_000L), Le64(4 * 10_000_000L), Le64(3000), Le32(2), new byte[16]));
        var title = Utf16Z("Wma Title");
        var author = Utf16Z("Wma Artist");
        var content = AsfObject(AsfContentDescription, Concat(Le16(title.Length), Le16(author.Length), Le16(0), Le16(0), Le16(0), title, author));
        var picture = Concat([3], Le32(Png.Length), Utf16Z("image/png"), Utf16Z(""), Png);
        var extended = AsfObject(AsfExtendedContentDescription, Concat(
            Le16(4),
            AsfDescriptor("WM/Track", 3, Le32(4)), // counts from 0: track 5
            AsfDescriptor("WM/Picture", 1, picture),
            AsfDescriptor("WM/AlbumTitle", 0, Utf16Z("Wma Album")),
            AsfDescriptor("WM/PartOfSet", 0, Utf16Z("2/3"))));
        var children = Concat(fileProperties, content, extended);
        return Concat(AsfHeader, Le64(30 + children.Length), Le32(3), [1, 2], children, new byte[200]);
    }

    [Fact]
    public void Wma_ReadsTheHeaderObjects()
    {
        var tags = Read(WmaFile());

        Assert.Equal("Wma Title", tags.Title);
        Assert.Equal("Wma Artist", tags.Artist);
        Assert.Equal("Wma Album", tags.Album);
        Assert.Equal(5, tags.TrackNumber);
        Assert.Equal(2, tags.DiscNumber);
        Assert.Equal(TimeSpan.FromSeconds(4), tags.Duration); // the 3 s preroll is not part of the track
        Assert.NotNull(tags.CoverArt);
        Assert.Equal(Png, tags.CoverArt.Data.ToArray());
        Assert.Null(Read(WmaFile(), includeCoverArt: false).CoverArt);
    }

    // ---------------------------------------------------------------- AAC and MP3 built in code

    [Fact]
    public void Aac_AfterAnId3Tag_GivesTheTagsAndTheFrameCount()
    {
        var file = Concat(
            Ascii("ID3"), [3, 0, 0], Syncsafe(22), Id3Frame23("TIT2", Concat([0], Ascii("Aac Title"))), new byte[2],
            File.ReadAllBytes(FixturePath("tiny.aac")));

        var tags = Read(file);

        Assert.Equal("Aac Title", tags.Title);
        Assert.Equal(0.64, tags.Duration!.Value.TotalSeconds, precision: 6);
    }

    [Fact]
    public void Aac_LongerThanTheWalk_IsCountedFromTheFrameSize()
    {
        // 44.1 kHz stereo frames of 400 bytes; 8000 frames is 3.2 MB, past the 2 MB that are walked.
        const int frameLength = 400;
        var frame = new byte[frameLength];
        byte[] header = [0xFF, 0xF1, (1 << 6) | (4 << 2), (2 << 6) | (frameLength >> 11), (frameLength >> 3) & 0xFF, ((frameLength & 7) << 5) | 0x1F, 0xFC];
        header.CopyTo(frame, 0);
        var file = Concat([.. Enumerable.Repeat(frame, 8000)]);

        var tags = AudioTagReader.ReadUnguarded(new MemoryStream(file), extension: ".aac");

        Assert.Equal(8000 * 1024 / 44100.0, tags.Duration!.Value.TotalSeconds, precision: 3);
    }

    [Theory]
    [InlineData("LAME", 576, 1000, 100 * 1152 - 1576)]
    [InlineData("Lavf", 0, 0, 100 * 1152)]
    [InlineData("XYZW", 576, 1000, 100 * 1152)] // not a LAME tag: nothing is subtracted
    [InlineData("LAME", 4095, 4095, 100 * 1152 - 8190)]
    public void Mp3_XingFrameCount_LessTheLameDelayAndPadding(string encoder, int delay, int padding, int samples)
    {
        // MPEG-1 Layer III 128 kbit/s 44.1 kHz stereo: Xing at 36; all four fields (frames, bytes, TOC, quality) are there.
        var frame = new byte[417];
        byte[] header = [0xFF, 0xFB, 0x90, 0x40];
        header.CopyTo(frame, 0);
        Concat(Ascii("Xing"), Be32(0x0F), Be32(100), Be32(41700), new byte[100], Be32(50)).CopyTo(frame, 36);
        var lame = 36 + 120;
        Ascii(encoder + "3.100").CopyTo(frame, lame);
        frame[lame + 21] = (byte)(delay >> 4);
        frame[lame + 22] = (byte)(((delay & 0xF) << 4) | (padding >> 8));
        frame[lame + 23] = (byte)padding;
        var file = Concat(frame, frame, frame);

        var tags = AudioTagReader.ReadUnguarded(new MemoryStream(file), extension: ".mp3");

        Assert.Equal(samples / 44100.0, tags.Duration!.Value.TotalSeconds, precision: 6);
    }

    // ---------------------------------------------------------------- every format

    public static TheoryData<string> Fixtures =>
        ["tiny.ogg", "tiny.opus", "tiny.wav", "tiny.wma", "tiny.aac", "tiny.mp3", "built.ogg", "built.wma", "built.wav"];

    private static byte[] Fixture(string name) => name switch
    {
        "built.ogg" => OggVorbisFile(),
        "built.wma" => WmaFile(),
        "built.wav" => WavFile([Chunk("fmt ", PcmFormat(8000, 1, 8)), Chunk("LIST", Concat(Ascii("INFO"), Chunk("INAM", Ascii("x")))), Chunk("data", new byte[64])]),
        _ => File.ReadAllBytes(FixturePath(name)),
    };

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void EveryCutOffLength_ParsesWithoutAnException(string name)
    {
        var file = Fixture(name);
        for (var length = 0; length <= file.Length; length++)
        {
            AudioTagReader.ReadUnguarded(new MemoryStream(file, 0, length), extension: Path.GetExtension(name));
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void DamagedBytes_ParseWithoutAnException(string name)
    {
        var original = Fixture(name);
        var random = new Random(name.Sum(static c => c));
        for (var round = 0; round < 500; round++)
        {
            var file = (byte[])original.Clone();
            var damage = random.Next(1, 9);
            for (var i = 0; i < damage; i++)
            {
                file[random.Next(file.Length)] = (byte)random.Next(256);
            }

            AudioTagReader.ReadUnguarded(new MemoryStream(file), extension: Path.GetExtension(name));
        }
    }

    // ---------------------------------------------------------------- builders

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", name);

    private static AudioTags Read(byte[] file, bool includeCoverArt = true) =>
        AudioTagReader.ReadUnguarded(new MemoryStream(file), includeCoverArt);

    private static byte[] OggPage(byte headerType, long granule, uint serial, byte[] lacing, byte[] body) =>
        Concat(Ascii("OggS"), [0, headerType], Le64(granule), Le32((int)serial), Le32(0), Le32(0), [(byte)lacing.Length], lacing, body);

    /// <summary>The packets as pages of one stream, at most 255 lacing values a page (the first page marks the stream start).</summary>
    private static byte[] OggStream(uint serial, params byte[][] packets)
    {
        var segments = new List<(byte Lacing, int Offset)>();
        var data = Concat(packets);
        var offset = 0;
        foreach (var packet in packets)
        {
            foreach (var lacing in Lacing(packet.Length))
            {
                segments.Add((lacing, offset));
                offset += lacing;
            }
        }

        var pages = new List<byte[]>();
        for (var start = 0; start < segments.Count; start += 255)
        {
            var page = segments.Skip(start).Take(255).ToList();
            var bodyStart = page[0].Offset;
            var bodyEnd = page[^1].Offset + page[^1].Lacing;
            var continued = start > 0 && segments[start - 1].Lacing == 255;
            var granule = page[^1].Lacing == 255 ? -1 : 0;
            pages.Add(OggPage(
                (byte)((start == 0 ? 0x02 : 0) | (continued ? 0x01 : 0)), granule, serial,
                [.. page.Select(static s => s.Lacing)], data[bodyStart..bodyEnd]));
        }

        return Concat([.. pages]);
    }

    private static byte[] Lacing(int length)
    {
        var values = Enumerable.Repeat((byte)255, length / 255).ToList();
        values.Add((byte)(length % 255));
        return [.. values];
    }

    private static byte[] VorbisComments(params string[] comments)
    {
        var vendor = Ascii("test");
        var parts = new List<byte[]> { Le32(vendor.Length), vendor, Le32(comments.Length) };
        foreach (var comment in comments)
        {
            var bytes = Encoding.UTF8.GetBytes(comment);
            parts.Add(Le32(bytes.Length));
            parts.Add(bytes);
        }

        return Concat([.. parts]);
    }

    private static byte[] FlacPicture(int pictureType, string mimeType, byte[] image) =>
        Concat(Be32((uint)pictureType), Be32((uint)mimeType.Length), Ascii(mimeType), Be32(0), new byte[16], Be32((uint)image.Length), image);

    private static byte[] Id3Frame23(string id, byte[] data) => Concat(Ascii(id), Be32((uint)data.Length), [0, 0], data);

    private static byte[] Syncsafe(int value) =>
        [(byte)((value >> 21) & 0x7F), (byte)((value >> 14) & 0x7F), (byte)((value >> 7) & 0x7F), (byte)(value & 0x7F)];

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Be32(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Le16(int value) => [(byte)value, (byte)(value >> 8)];

    private static byte[] Le32(int value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)];

    private static byte[] Le64(long value) => Concat(Le32((int)value), Le32((int)(value >> 32)));

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(static part => part).ToArray();
}
