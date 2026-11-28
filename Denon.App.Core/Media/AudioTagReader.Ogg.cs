using System.Buffers.Binary;

namespace Denon.App.Core.Media;

/// <summary>
/// Ogg Vorbis and Ogg Opus: the first two packets of the first logical stream (the identification header and the
/// Vorbis comments, with a METADATA_BLOCK_PICTURE cover), and the duration from the granule position of the
/// stream's last page (Opus: less the pre-skip, at 48 kHz). The comment packet is read one comment at a time across
/// its pages, so a cover that is not wanted (or too large) is skipped by a seek and the comments after it are read.
/// </summary>
public static partial class AudioTagReader
{
    private const int OggPageHeaderLength = 27;

    /// <summary>An Ogg page is at most 27 + 255 + 255 × 255 bytes; the last page lies within this many bytes of the end.</summary>
    private const int OggTailBytes = 65307 + OggPageHeaderLength;

    /// <summary>The longest base64 cover comment that is read: a cover of <see cref="MaxCoverArtBytes"/> and its FLAC picture fields.</summary>
    private const long MaxOggPictureCommentBytes = (MaxCoverArtBytes + MaxTextBytes) / 3 * 4;

    /// <summary>One Ogg page header: the granule position, the stream serial number, where the body starts and its lacing values.</summary>
    private readonly record struct OggPage(long Granule, uint Serial, bool IsFirst, long BodyStart, byte[] Lacing)
    {
        public long BodyLength => Lacing.Sum(static l => (long)l);

        public long End => BodyStart + BodyLength;
    }

    private static void ReadOgg(Stream stream, TagBuilder tags)
    {
        var packets = OggPacketReader.Open(stream);
        if (packets is null)
        {
            return;
        }

        var head = packets.Read(64);
        long preSkip;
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
            preSkip = 0;
            sampleRate = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(12, 4)), int.MaxValue);
            commentMagic = "\u0003vorbis"u8;
        }
        else
        {
            return; // another codec (Ogg FLAC, Speex, Theora)
        }

        if (packets.NextPacket() && packets.Read(commentMagic.Length).AsSpan().SequenceEqual(commentMagic))
        {
            ReadOggComments(packets, tags);
        }

        if (ReadOggLastGranule(stream, packets.Serial) is { } last && sampleRate > 0 && last > preSkip)
        {
            tags.OfferDuration(Seconds((last - preSkip) / (double)sampleRate));
        }
    }

    /// <summary>The Vorbis comment fields after the packet's magic: vendor, count, then each comment with its length.</summary>
    private static void ReadOggComments(OggPacketReader packet, TagBuilder tags)
    {
        if (!packet.TryReadLe32(out var vendorLength) || !packet.Skip(vendorLength) || !packet.TryReadLe32(out var count))
        {
            return;
        }

        for (uint i = 0; i < count; i++)
        {
            if (!packet.TryReadLe32(out var length))
            {
                return;
            }

            // The key decides whether the value is read: "METADATA_BLOCK_PICTURE=" is the longest key that is used.
            var prefix = packet.Read(Math.Min(length, 32));
            if (prefix.Length < Math.Min(length, 32))
            {
                return;
            }

            var equals = Array.IndexOf(prefix, (byte)'=');
            var isPicture = equals > 0
                && System.Text.Encoding.ASCII.GetString(prefix, 0, equals).Equals("METADATA_BLOCK_PICTURE", StringComparison.OrdinalIgnoreCase);
            var wanted = isPicture ? tags.IncludeCoverArt && length <= MaxOggPictureCommentBytes : length <= MaxTextBytes;
            var rest = length - prefix.Length;
            if (!wanted)
            {
                if (!packet.Skip(rest))
                {
                    return;
                }

                continue;
            }

            var restBytes = packet.Read(rest);
            if (restBytes.Length < rest)
            {
                return;
            }

            ApplyVorbisComment([.. prefix, .. restBytes], tags);
        }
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

    /// <summary>
    /// Reads the packets of the file's first logical stream as a byte stream: a packet goes on over the lacing
    /// segments and pages until a segment shorter than 255 bytes. Pages of other streams are passed over.
    /// </summary>
    private sealed class OggPacketReader
    {
        private readonly Stream _stream;
        private byte[] _lacing;
        private int _segment; // the current lacing segment on the page
        private int _segmentLeft; // bytes of it that are not read yet
        private long _position; // in the stream: the next byte of the segment
        private long _nextPage;
        private bool _failed; // the file ended or a page was bad: every read gives nothing

        private OggPacketReader(Stream stream, OggPage first)
        {
            _stream = stream;
            Serial = first.Serial;
            _lacing = first.Lacing;
            _position = first.BodyStart;
            _nextPage = first.End;
            _segment = -1;
            _failed = !NextSegment();
        }

        public uint Serial { get; }

        /// <summary>The reader at the first packet, or null when the file does not start with a stream's first page.</summary>
        public static OggPacketReader? Open(Stream stream) =>
            TryReadOggPage(stream, 0, out var page) && page.IsFirst ? new OggPacketReader(stream, page) : null;

        /// <summary>Up to <paramref name="count"/> bytes of the current packet. Fewer mean the packet or the file ended.</summary>
        public byte[] Read(long count)
        {
            var result = new MemoryStream((int)Math.Min(count, 64 * 1024));
            while (count > 0 && Advance(out var take, count))
            {
                _stream.Position = _position;
                var bytes = ReadUpTo(_stream, take);
                result.Write(bytes);
                if (bytes.Length < take)
                {
                    _failed = true;
                    break;
                }

                Consume(take);
                count -= take;
            }

            return result.ToArray();
        }

        /// <summary>Skips <paramref name="count"/> bytes of the current packet. False means the packet or the file ended first.</summary>
        public bool Skip(long count)
        {
            while (count > 0 && Advance(out var take, count))
            {
                Consume(take);
                count -= take;
            }

            return count == 0;
        }

        public bool TryReadLe32(out uint value)
        {
            var bytes = Read(4);
            value = bytes.Length == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : 0;
            return bytes.Length == 4;
        }

        /// <summary>Skips the rest of the current packet and moves to the start of the next one.</summary>
        public bool NextPacket()
        {
            Skip(long.MaxValue);
            return !_failed && NextSegment();
        }

        /// <summary>How many bytes can be taken from the current segment now (moving on to the next segment of the same packet).</summary>
        private bool Advance(out int take, long wanted)
        {
            take = 0;
            while (!_failed && _segmentLeft == 0)
            {
                if (_lacing[_segment] < 255 || !NextSegment())
                {
                    return false; // the packet ends with this segment
                }
            }

            take = (int)Math.Min(_segmentLeft, wanted);
            return !_failed;
        }

        private void Consume(int count)
        {
            _position += count;
            _segmentLeft -= count;
        }

        /// <summary>Moves to the next lacing segment, on the next page of the stream when this page has no more.</summary>
        private bool NextSegment()
        {
            _segment++;
            while (_segment >= _lacing.Length)
            {
                if (!TryReadOggPage(_stream, _nextPage, out var page))
                {
                    _failed = true;
                    return false;
                }

                _nextPage = page.End;
                if (page.Serial == Serial)
                {
                    _lacing = page.Lacing;
                    _position = page.BodyStart;
                    _segment = 0;
                }
            }

            _segmentLeft = _lacing[_segment];
            return true;
        }
    }
}
