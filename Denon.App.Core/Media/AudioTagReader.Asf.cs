using System.Buffers.Binary;
using System.Text;

namespace Denon.App.Core.Media;

/// <summary>
/// WMA (ASF): the duration from the File Properties object (play duration less the preroll), the title and author
/// from the Content Description object, and the album, album artist, track, disc and cover (WM/Picture) from the
/// Extended Content Description object. All of them are children of the Header object at the start of the file.
/// </summary>
public static partial class AudioTagReader
{
    private const int AsfObjectHeaderLength = 24; // a 16-byte GUID and a 64-bit size

    // The GUIDs as they are stored (the first three fields little-endian).
    private static ReadOnlySpan<byte> AsfHeaderGuid =>
        [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];

    private static ReadOnlySpan<byte> AsfFilePropertiesGuid =>
        [0xA1, 0xDC, 0xAB, 0x8C, 0x47, 0xA9, 0xCF, 0x11, 0x8E, 0xE4, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65];

    private static ReadOnlySpan<byte> AsfContentDescriptionGuid =>
        [0x33, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];

    private static ReadOnlySpan<byte> AsfExtendedContentDescriptionGuid =>
        [0x40, 0xA4, 0xD0, 0xD2, 0x07, 0xE3, 0xD2, 0x11, 0x97, 0xF0, 0x00, 0xA0, 0xC9, 0x5E, 0xA8, 0x50];

    private const int AsfUnicode = 0;
    private const int AsfBytes = 1;
    private const int AsfDword = 3;
    private const int AsfQword = 4;
    private const int AsfWord = 5;

    private static bool IsAsf(ReadOnlySpan<byte> head) => head.Length >= 16 && head[..16].SequenceEqual(AsfHeaderGuid);

    private static void ReadAsf(Stream stream, TagBuilder tags)
    {
        stream.Position = 0;
        var header = ReadUpTo(stream, 30);
        if (header.Length < 30 || !IsAsf(header))
        {
            return;
        }

        var headerEnd = (long)Math.Min(BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16, 8)), (ulong)stream.Length);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24, 4));
        var position = 30L;
        for (var i = 0; i < Math.Min(count, 1024) && position + AsfObjectHeaderLength <= headerEnd; i++)
        {
            stream.Position = position;
            var objectHeader = ReadUpTo(stream, AsfObjectHeaderLength);
            if (objectHeader.Length < AsfObjectHeaderLength)
            {
                return;
            }

            var size = BinaryPrimitives.ReadUInt64LittleEndian(objectHeader.AsSpan(16, 8));
            if (size < AsfObjectHeaderLength || size > (ulong)(headerEnd - position))
            {
                return;
            }

            var guid = objectHeader.AsSpan(0, 16);
            var dataStart = position + AsfObjectHeaderLength;
            var dataEnd = position + (long)size;
            if (guid.SequenceEqual(AsfFilePropertiesGuid))
            {
                ParseAsfFileProperties(ReadUpTo(stream, Math.Min(dataEnd - dataStart, 80)), tags);
            }
            else if (guid.SequenceEqual(AsfContentDescriptionGuid) && dataEnd - dataStart <= 5 * 2 * ushort.MaxValue + 10)
            {
                ParseAsfContentDescription(ReadUpTo(stream, dataEnd - dataStart), tags);
            }
            else if (guid.SequenceEqual(AsfExtendedContentDescriptionGuid))
            {
                ReadAsfExtendedContentDescription(stream, dataStart, dataEnd, tags);
            }

            position = dataEnd;
        }
    }

    /// <summary>The play duration and the send duration count 100 ns; the preroll counts milliseconds and is part of the play duration.</summary>
    private static void ParseAsfFileProperties(ReadOnlySpan<byte> data, TagBuilder tags)
    {
        if (data.Length < 64)
        {
            return;
        }

        var playDuration = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(40, 8));
        var preroll = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(56, 8));
        var flags = data.Length >= 68 ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(64, 4)) : 0;
        if ((flags & 0x1) != 0 || playDuration == 0)
        {
            return; // a broadcast: the duration is not known
        }

        tags.OfferDuration(Seconds((playDuration / 1e7) - (preroll / 1e3)));
    }

    /// <summary>Five 16-bit lengths (title, author, copyright, description, rating), then the UTF-16 strings.</summary>
    private static void ParseAsfContentDescription(ReadOnlySpan<byte> data, TagBuilder tags)
    {
        if (data.Length < 10)
        {
            return;
        }

        int titleLength = BinaryPrimitives.ReadUInt16LittleEndian(data);
        int authorLength = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        var position = 10;
        if (position + titleLength > data.Length)
        {
            return;
        }

        tags.OfferTitle(DecodeAsfString(data.Slice(position, titleLength)));
        position += titleLength;
        if (position + authorLength <= data.Length)
        {
            tags.OfferArtist(DecodeAsfString(data.Slice(position, authorLength)));
        }
    }

    /// <summary>
    /// A count, then descriptors: a name, a value type and the value. It reads from the stream one descriptor at a
    /// time, so a large picture is skipped by a seek when the cover is not wanted.
    /// </summary>
    private static void ReadAsfExtendedContentDescription(Stream stream, long position, long end, TagBuilder tags)
    {
        stream.Position = position;
        var countBytes = ReadUpTo(stream, 2);
        if (countBytes.Length < 2)
        {
            return;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(countBytes);
        int? zeroBasedTrack = null;
        position += 2;
        for (var i = 0; i < count && position + 2 <= end; i++)
        {
            stream.Position = position;
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(ReadUpTo(stream, 2));
            if (position + 2 + nameLength + 4 > end)
            {
                return;
            }

            var name = DecodeAsfString(ReadUpTo(stream, nameLength));
            var typeAndLength = ReadUpTo(stream, 4);
            if (typeAndLength.Length < 4)
            {
                return;
            }

            int type = BinaryPrimitives.ReadUInt16LittleEndian(typeAndLength);
            int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(typeAndLength.AsSpan(2));
            var valueStart = position + 2 + nameLength + 4;
            if (valueStart + valueLength > end)
            {
                return;
            }

            position = valueStart + valueLength;
            var isPicture = string.Equals(name, "WM/Picture", StringComparison.OrdinalIgnoreCase);
            if (isPicture ? !tags.IncludeCoverArt || type != AsfBytes : !IsAsfTextField(name))
            {
                continue;
            }

            var value = ReadUpTo(stream, valueLength);
            if (value.Length < valueLength)
            {
                return;
            }

            if (isPicture)
            {
                ParseAsfPicture(value, tags);
                continue;
            }

            var text = type switch
            {
                AsfUnicode => DecodeAsfString(value),
                AsfDword when value.Length >= 4 => BinaryPrimitives.ReadUInt32LittleEndian(value).ToString(System.Globalization.CultureInfo.InvariantCulture),
                AsfQword when value.Length >= 8 => BinaryPrimitives.ReadUInt64LittleEndian(value).ToString(System.Globalization.CultureInfo.InvariantCulture),
                AsfWord when value.Length >= 2 => BinaryPrimitives.ReadUInt16LittleEndian(value).ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => null,
            };
            switch (name.ToUpperInvariant())
            {
                case "WM/ALBUMTITLE":
                    tags.OfferAlbum(text);
                    break;
                case "WM/ALBUMARTIST":
                    tags.OfferAlbumArtist(text);
                    break;
                case "WM/TRACKNUMBER":
                    tags.OfferTrackNumber(text);
                    break;
                case "WM/TRACK" when int.TryParse(text, out var zeroBased) && zeroBased is >= 0 and < int.MaxValue:
                    zeroBasedTrack ??= zeroBased + 1;
                    break;
                case "WM/PARTOFSET":
                    tags.OfferDiscNumber(text);
                    break;
            }
        }

        // The old WM/Track counts from 0. WM/TrackNumber wins when both are there.
        if (zeroBasedTrack is { } track)
        {
            tags.OfferTrackNumber(track);
        }
    }

    private static bool IsAsfTextField(string name) =>
        name.ToUpperInvariant() is "WM/ALBUMTITLE" or "WM/ALBUMARTIST" or "WM/TRACKNUMBER" or "WM/TRACK" or "WM/PARTOFSET";

    /// <summary>WM/Picture: a picture type byte, a 32-bit size, the MIME type and description (UTF-16, zero-ended), then the image.</summary>
    private static void ParseAsfPicture(ReadOnlySpan<byte> value, TagBuilder tags)
    {
        if (value.Length < 5)
        {
            return;
        }

        var pictureType = value[0];
        var size = BinaryPrimitives.ReadUInt32LittleEndian(value[1..]);
        var mimeEnd = FindEndOfString(value, 5, isWide: true);
        if (mimeEnd < 0)
        {
            return;
        }

        var dataStart = FindEndOfString(value, mimeEnd, isWide: true);
        if (dataStart < 0 || size > (uint)(value.Length - dataStart))
        {
            return;
        }

        var mimeType = Encoding.Unicode.GetString(value[5..(mimeEnd - 2)]);
        tags.OfferCoverArt(value.Slice(dataStart, (int)size), mimeType, pictureType == FrontCoverPictureType);
    }

    /// <summary>UTF-16LE text, usually ending with a zero character.</summary>
    private static string DecodeAsfString(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.Unicode.GetString(bytes[..(bytes.Length & ~1)]);
        var zero = text.IndexOf('\0');
        return zero >= 0 ? text[..zero] : text;
    }
}
