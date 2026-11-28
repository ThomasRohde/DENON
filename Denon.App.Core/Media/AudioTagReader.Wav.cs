using System.Buffers.Binary;
using System.Text;

namespace Denon.App.Core.Media;

/// <summary>
/// WAV (RIFF, RF64, BW64): the duration from the <c>fmt </c> and <c>data</c> chunks (RF64: the 64-bit size in
/// <c>ds64</c>; a compressed format: the <c>fact</c> sample count), and the tags from an <c>id3 </c> chunk (an ID3v2
/// tag) or the <c>LIST</c>/<c>INFO</c> chunk. An ID3 chunk wins over INFO.
/// </summary>
public static partial class AudioTagReader
{
    private const int WavFormatPcm = 1;
    private const int WavFormatFloat = 3;
    private const int WavFormatExtensible = 0xFFFE;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static void ReadWav(Stream stream, bool isRf64, TagBuilder tags)
    {
        long? ds64DataSize = null;
        long? factSamples = null;
        long? dataSize = null;
        int formatTag = 0, sampleRate = 0;
        long byteRate = 0;
        long id3Start = -1;
        long infoStart = -1, infoEnd = -1;

        var position = 12L;
        for (var chunk = 0; chunk < 1024 && position + 8 <= stream.Length; chunk++)
        {
            stream.Position = position;
            var header = ReadUpTo(stream, 8);
            if (header.Length < 8)
            {
                break;
            }

            var id = Encoding.ASCII.GetString(header, 0, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
            var dataStart = position + 8;
            switch (id)
            {
                case "ds64" when isRf64:
                    var ds64 = ReadUpTo(stream, Math.Min(size, 28));
                    if (ds64.Length >= 16)
                    {
                        ds64DataSize = BinaryPrimitives.ReadInt64LittleEndian(ds64.AsSpan(8, 8));
                    }

                    break;
                case "fmt ":
                    var format = ReadUpTo(stream, Math.Min(size, 40));
                    if (format.Length >= 16)
                    {
                        formatTag = BinaryPrimitives.ReadUInt16LittleEndian(format.AsSpan(0, 2));
                        sampleRate = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(format.AsSpan(4, 4)), int.MaxValue);
                        byteRate = BinaryPrimitives.ReadUInt32LittleEndian(format.AsSpan(8, 4));
                    }

                    break;
                case "fact":
                    var fact = ReadUpTo(stream, Math.Min(size, 4));
                    if (fact.Length == 4)
                    {
                        factSamples = BinaryPrimitives.ReadUInt32LittleEndian(fact);
                    }

                    break;
                case "data":
                    if (isRf64 && size == uint.MaxValue && ds64DataSize is { } large)
                    {
                        size = large;
                    }

                    // A file that was still being written can have a size of 0 or past the end: the rest of the file is audio.
                    var available = stream.Length - dataStart;
                    dataSize = size == 0 || size > available ? available : size;
                    size = dataSize.Value;
                    break;
                case "id3 " or "ID3 ":
                    id3Start = dataStart;
                    break;
                case "LIST":
                    var listType = ReadUpTo(stream, 4);
                    if (listType.AsSpan().SequenceEqual("INFO"u8))
                    {
                        infoStart = dataStart + 4;
                        infoEnd = Math.Min(dataStart + size, stream.Length);
                    }

                    break;
            }

            position = dataStart + size + (size & 1); // chunks are padded to an even length
        }

        if (id3Start >= 0)
        {
            ReadId3v2(stream, id3Start, tags);
        }

        if (infoStart >= 0)
        {
            ReadWavInfo(stream, infoStart, infoEnd, tags);
        }

        var isPcm = formatTag is WavFormatPcm or WavFormatFloat or WavFormatExtensible;
        if (!isPcm && factSamples is > 0 && sampleRate > 0)
        {
            tags.OfferDuration(Seconds(factSamples.Value / (double)sampleRate));
        }
        else if (dataSize is > 0 && byteRate > 0)
        {
            tags.OfferDuration(Seconds(dataSize.Value / (double)byteRate));
        }
    }

    /// <summary>The INFO sub-chunks: INAM title, IART artist, IPRD album, IPRT or ITRK track number. Text is UTF-8, else Latin-1.</summary>
    private static void ReadWavInfo(Stream stream, long position, long end, TagBuilder tags)
    {
        for (var item = 0; item < 256 && position + 8 <= end; item++)
        {
            stream.Position = position;
            var header = ReadUpTo(stream, 8);
            if (header.Length < 8)
            {
                return;
            }

            var id = Encoding.ASCII.GetString(header, 0, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
            if (size <= MaxTextBytes && id is "INAM" or "IART" or "IPRD" or "IPRT" or "ITRK")
            {
                var value = DecodeWavText(ReadUpTo(stream, Math.Min(size, end - position - 8)));
                switch (id)
                {
                    case "INAM":
                        tags.OfferTitle(value);
                        break;
                    case "IART":
                        tags.OfferArtist(value);
                        break;
                    case "IPRD":
                        tags.OfferAlbum(value);
                        break;
                    default:
                        tags.OfferTrackNumber(value);
                        break;
                }
            }

            position += 8 + size + (size & 1);
        }
    }

    private static string DecodeWavText(byte[] bytes)
    {
        var zero = Array.IndexOf(bytes, (byte)0);
        var text = zero >= 0 ? bytes.AsSpan(0, zero) : bytes;
        try
        {
            return StrictUtf8.GetString(text);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(text);
        }
    }
}
