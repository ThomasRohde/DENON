namespace Denon.App.Core.Media;

/// <summary>
/// Raw AAC (ADTS): the tags come from an ID3v2 tag at the start or an ID3v1 tag at the end (read by the caller).
/// The duration counts the ADTS frames, 1024 samples per raw data block. The frames are walked through the first
/// <see cref="AdtsWalkBytes"/>; a longer file is counted from the average frame size of that part, so a
/// variable-bitrate file gets an estimate. Raw AAC stores no encoder delay, so the count includes the encoder's
/// priming samples (about 20 ms at 48 kHz).
/// </summary>
public static partial class AudioTagReader
{
    private const int AdtsWalkBytes = 2 * 1024 * 1024; // about 90 s at 192 kbit/s
    private const int AdtsSamplesPerBlock = 1024;

    private static readonly int[] AdtsSampleRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    /// <summary>An ADTS header: 12 sync bits, layer 0. The frame length counts the header.</summary>
    private static bool TryParseAdtsHeader(ReadOnlySpan<byte> bytes, int offset, out int frameLength, out int sampleRate, out int blocks)
    {
        frameLength = sampleRate = blocks = 0;
        if (offset < 0 || offset + 7 > bytes.Length || bytes[offset] != 0xFF || (bytes[offset + 1] & 0xF6) != 0xF0)
        {
            return false;
        }

        var rateIndex = (bytes[offset + 2] >> 2) & 0x0F;
        if (rateIndex >= AdtsSampleRates.Length)
        {
            return false;
        }

        var hasCrc = (bytes[offset + 1] & 0x01) == 0;
        frameLength = ((bytes[offset + 3] & 0x03) << 11) | (bytes[offset + 4] << 3) | (bytes[offset + 5] >> 5);
        if (frameLength < (hasCrc ? 9 : 7))
        {
            return false;
        }

        sampleRate = AdtsSampleRates[rateIndex];
        blocks = (bytes[offset + 6] & 0x03) + 1;
        return true;
    }

    private static bool StartsWithAdts(ReadOnlySpan<byte> head) => TryParseAdtsHeader(head, 0, out _, out _, out _);

    private static void ReadAdtsDuration(Stream stream, long audioStart, long audioEnd, TagBuilder tags)
    {
        stream.Position = audioStart;
        var search = ReadUpTo(stream, Math.Min(MpegFrameSearchBytes, audioEnd - audioStart));
        var first = -1;
        for (var i = 0; i + 7 <= search.Length; i++)
        {
            // A real frame is followed by another frame header (when it is in the buffer).
            if (TryParseAdtsHeader(search, i, out var length, out _, out _)
                && (i + length + 7 > search.Length || TryParseAdtsHeader(search, i + length, out _, out _, out _)))
            {
                first = i;
                break;
            }
        }

        if (first < 0)
        {
            return;
        }

        var start = audioStart + first;
        var walkEnd = Math.Min(audioEnd, start + AdtsWalkBytes);
        var buffer = new byte[64 * 1024];
        long position = start, samples = 0;
        var sampleRate = 0;
        while (position + 7 <= walkEnd)
        {
            stream.Position = position;
            var read = ReadUpTo(stream, Math.Min(buffer.Length, walkEnd - position));
            var offset = 0;
            while (offset + 7 <= read.Length && TryParseAdtsHeader(read, offset, out var length, out var rate, out var blocks))
            {
                if (position + offset + length > audioEnd)
                {
                    break; // the last frame is cut off
                }

                sampleRate = rate;
                samples += blocks * AdtsSamplesPerBlock;
                offset += length;
            }

            if (offset == 0)
            {
                break; // not a frame header: the end of the audio, or damaged data
            }

            position += offset;
            if (offset + 7 <= read.Length)
            {
                break; // a bad header inside the buffer
            }
        }

        var walked = position - start;
        if (samples == 0 || sampleRate == 0 || walked == 0)
        {
            return;
        }

        // An ADTS frame is at most 8191 bytes: a walk that ended that close to its limit ran through it.
        if (walkEnd < audioEnd && position + 8192 > walkEnd)
        {
            samples = (long)(samples * ((audioEnd - start) / (double)walked)); // the rest of a long file, at the same frame size
        }

        tags.OfferDuration(Seconds(samples / (double)sampleRate));
    }
}
