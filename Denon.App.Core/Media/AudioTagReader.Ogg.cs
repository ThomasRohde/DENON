using System.Buffers.Binary;

namespace Denon.App.Core.Media;

/// <summary>
/// Ogg Vorbis and Ogg Opus: the first two packets of the first logical stream (the identification header and the
/// Vorbis comments, with a METADATA_BLOCK_PICTURE cover), and the duration from the granule position of the
/// stream's last page (Opus: less the pre-skip, at 48 kHz).
/// </summary>
public static partial class AudioTagReader
{
    private const int OggPageHeaderLength = 27;

    /// <summary>An Ogg page is at most 27 + 255 + 255 × 255 bytes; the last page lies within this many bytes of the end.</summary>
    private const int OggTailBytes = 65307 + OggPageHeaderLength;

    /// <summary>One Ogg page header: the granule position, the stream serial number, where the body starts and its lacing values.</summary>
    private readonly record struct OggPage(long Granule, uint Serial, bool IsFirst, long BodyStart, byte[] Lacing)
    {
        public long BodyLength => Lacing.Sum(static l => (long)l);

        public long End => BodyStart + BodyLength;
    }

    private static void ReadOgg(Stream stream, TagBuilder tags)
    {
        // A cover in the comments can be large. Without the cover, text past this size is not read.
        var commentLimit = tags.IncludeCoverArt ? (MaxCoverArtBytes / 3 * 4) + MaxTextBytes : 1024 * 1024;
        var packets = ReadOggHeaderPackets(stream, commentLimit, out var serial);
        if (packets.Count == 0)
        {
            return;
        }

        var head = packets[0];
        long? preSkip;
        int sampleRate;
        ReadOnlySpan<byte> commentMagic;
        if (head.Length >= 19 && head.AsSpan().StartsWith("OpusHead"u8))
        {
            preSkip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10, 2));
            sampleRate = 48000; // Opus granule positions always count 48 kHz samples
            commentMagic = "OpusTags"u8;
        }
        else if (head.Length >= 16 && head[0] == 1 && head.AsSpan(1, 6).SequenceEqual("vorbis"u8))
        {
            preSkip = null;
            sampleRate = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12, 4)), int.MaxValue);
            commentMagic = "\u0003vorbis"u8;
        }
        else
        {
            return; // another codec (Ogg FLAC, Speex, Theora)
        }

        if (packets.Count > 1 && packets[1].AsSpan().StartsWith(commentMagic))
        {
            ParseVorbisComments(packets[1].AsSpan(commentMagic.Length), tags);
        }

        var granule = ReadOggLastGranule(stream, serial);
        if (granule is { } last && sampleRate > 0)
        {
            var samples = last - (preSkip ?? 0);
            if (samples > 0)
            {
                tags.OfferDuration(Seconds(samples / (double)sampleRate));
            }
        }
    }

    /// <summary>
    /// The first two packets of the first stream. A packet longer than <paramref name="packetLimit"/> is cut there.
    /// Pages of other streams in the file are skipped.
    /// </summary>
    private static List<byte[]> ReadOggHeaderPackets(Stream stream, int packetLimit, out uint serial)
    {
        serial = 0;
        var packets = new List<byte[]>(2);
        var current = new MemoryStream();
        var hasSerial = false;
        var position = 0L;
        for (var pageIndex = 0; pageIndex < 4096 && packets.Count < 2; pageIndex++)
        {
            if (!TryReadOggPage(stream, position, out var page))
            {
                break;
            }

            position = page.End;
            if (!hasSerial)
            {
                if (!page.IsFirst)
                {
                    break; // the file must start with a stream's first page
                }

                serial = page.Serial;
                hasSerial = true;
            }
            else if (page.Serial != serial)
            {
                continue;
            }

            stream.Position = page.BodyStart;
            var body = ReadUpTo(stream, page.BodyLength);
            var offset = 0;
            foreach (var lacing in page.Lacing)
            {
                if (offset + lacing > body.Length)
                {
                    return packets; // the file ends inside the page
                }

                var room = packetLimit - (int)current.Length;
                current.Write(body, offset, Math.Clamp(lacing, 0, Math.Max(0, room)));
                offset += lacing;
                if (lacing < 255)
                {
                    packets.Add(current.ToArray());
                    current.SetLength(0);
                    if (packets.Count == 2)
                    {
                        break;
                    }
                }
            }

            if (current.Length >= packetLimit)
            {
                packets.Add(current.ToArray()); // the cut-off comment packet: the comments before the cut are read
                break;
            }
        }

        return packets;
    }

    /// <summary>The granule position of the last page of the stream, found in the file's last 64 KB. Null when there is none.</summary>
    private static long? ReadOggLastGranule(Stream stream, uint serial)
    {
        var start = Math.Max(0, stream.Length - OggTailBytes);
        stream.Position = start;
        var tail = ReadUpTo(stream, OggTailBytes);
        for (var i = tail.Length - OggPageHeaderLength; i >= 0; i--)
        {
            if (tail[i] != (byte)'O' || !tail.AsSpan(i, 4).SequenceEqual("OggS"u8) || tail[i + 4] != 0)
            {
                continue;
            }

            var granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 6, 8));
            var pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 14, 4));
            if (pageSerial == serial && granule > 0 && TryReadOggPage(stream, start + i, out var page) && page.End <= stream.Length)
            {
                return granule; // -1 means no packet ends on the page: look further back
            }
        }

        return null;
    }

    private static bool TryReadOggPage(Stream stream, long position, out OggPage page)
    {
        page = default;
        if (position < 0 || position + OggPageHeaderLength > stream.Length)
        {
            return false;
        }

        stream.Position = position;
        var header = ReadUpTo(stream, OggPageHeaderLength);
        if (header.Length < OggPageHeaderLength || !header.AsSpan().StartsWith("OggS"u8) || header[4] != 0)
        {
            return false;
        }

        var lacing = ReadUpTo(stream, header[26]);
        if (lacing.Length < header[26])
        {
            return false;
        }

        page = new OggPage(
            BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(6, 8)),
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14, 4)),
            (header[5] & 0x02) != 0,
            position + OggPageHeaderLength + lacing.Length,
            lacing);
        return true;
    }
}
