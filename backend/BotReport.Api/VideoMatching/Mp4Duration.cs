using System.Buffers.Binary;

namespace BotReport.Api.VideoMatching;

/// <summary>
/// Reads a video's duration from the MP4/MOV container (moov → mvhd box), without ffmpeg.
/// Used by the "file + username + comments" lookup to filter candidate videos by length.
/// </summary>
public static class Mp4Duration
{
    public static double? TryReadSeconds(Stream stream)
    {
        try
        {
            if (!stream.CanSeek) return null;
            return FindMvhd(stream, 0, stream.Length, depth: 0);
        }
        catch (EndOfStreamException) { return null; }
        catch (IOException) { return null; }
    }

    private static double? FindMvhd(Stream s, long start, long end, int depth)
    {
        if (depth > 4) return null;
        var pos = start;
        Span<byte> header = stackalloc byte[16];
        while (pos + 8 <= end)
        {
            s.Position = pos;
            s.ReadExactly(header[..8]);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            var type = System.Text.Encoding.ASCII.GetString(header.Slice(4, 4));
            var headerLength = 8;
            if (size == 1) // 64-bit size follows
            {
                s.ReadExactly(header[8..16]);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..16]);
                headerLength = 16;
            }
            else if (size == 0) size = end - pos; // box runs to the end
            if (size < headerLength || pos + size > end) return null;

            if (type == "moov") return FindMvhd(s, pos + headerLength, pos + size, depth + 1);
            if (type == "mvhd") return ReadMvhd(s, pos + headerLength);
            pos += size;
        }
        return null;
    }

    private static double? ReadMvhd(Stream s, long bodyStart)
    {
        s.Position = bodyStart;
        Span<byte> buf = stackalloc byte[32];
        s.ReadExactly(buf[..4]);
        var version = buf[0];
        uint timescale;
        ulong duration;
        if (version == 1)
        {
            s.ReadExactly(buf[..28]); // creation(8) modification(8) timescale(4) duration(8)
            timescale = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(16, 4));
            duration = BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(20, 8));
        }
        else
        {
            s.ReadExactly(buf[..16]); // creation(4) modification(4) timescale(4) duration(4)
            timescale = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(8, 4));
            duration = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(12, 4));
        }
        return timescale == 0 ? null : (double)duration / timescale;
    }
}
