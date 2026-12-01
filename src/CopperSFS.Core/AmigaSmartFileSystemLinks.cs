using Amiga;

namespace CopperSFS;

public static partial class AmigaSmartFileSystemReadOnlyCore
{
    private const uint SoftLinks = 0x534C4E4B; // SLNK

    /// <summary>ACTION_READ_LINK on SFS and SFS2: find the first soft link on
    /// <paramref name="path"/> (relative to <paramref name="directory"/>) and
    /// return its stored target followed by the rest of the path, as
    /// SmartFilesystem 1.279 does. Returns the text length, -2 with
    /// ERROR_LINE_TOO_LONG when <paramref name="capacity"/> is too small, or
    /// -1. <paramref name="data"/> is a block-sized scratch buffer.</summary>
    public static int ReadLink<T>(ref T p, uint directory, APTR path, APTR output, int capacity,
        APTR metadata, APTR data, out DOS.Error error) where T : struct, IAmigaFileSystemPlatform
    {
        error = DOS.Error.None;
        uint length = 0;
        while (true)
        {
            if (path.IsNull || length > 255 || !p.IsMapped(APTR.FromPointer(path.Raw + length), 1))
            { error = DOS.Error.BadNumber; return -1; }
            if (p.ReadUInt8(path, (int)length) == 0) break;
            length++;
        }
        // Resolve each prefix ending at a component boundary; the first prefix
        // that names a soft link supplies the target.
        for (var end = 1u; end <= length; end++)
        {
            if (end < length && p.ReadUInt8(path, (int)end) != '/') continue;
            var last = p.ReadUInt8(path, (int)end - 1);
            if (last is (byte)'/' or (byte)':') continue;
            var node = Resolve(ref p, directory, path, end, metadata, out error);
            if (node == 0) return -1;
            if (!Open(ref p, metadata, out var v) || !Object(ref p, v, node, metadata, false, out var record, out var at))
            { error = DOS.Error.DiskNotValidated; return -1; }
            if ((p.ReadUInt8(record, at + 24 + v.Extra) & 64) == 0) continue;
            var block = p.ReadUInt32(record, at + 12);
            if (block == 0 || !Header(ref p, block, SoftLinks, data, v.Format) || p.ReadUInt32(data, 12) != node)
            { error = DOS.Error.DiskNotValidated; return -1; }
            var limit = p.BlockBytes - 24;
            var text = 0u;
            while (text < limit && p.ReadUInt8(data, 24 + (int)text) != 0) text++;
            if (text == limit) { error = DOS.Error.DiskNotValidated; return -1; }
            // A relative target replaces only the link's own component: keep
            // the path before it (volume and directories) so dos.library can
            // resolve the result from the same base. An absolute target
            // (containing a colon) stands alone.
            var prefix = end - 1;
            while (prefix != 0 && p.ReadUInt8(path, (int)prefix - 1) is not ((byte)'/' or (byte)':')) prefix--;
            for (var i = 0u; i < text; i++) if (p.ReadUInt8(data, 24 + (int)i) == ':') { prefix = 0; break; }
            // The separator after the link's component joins the remainder;
            // drop it when the target already ends in a separator.
            var suffix = end; var suffixLength = length - end;
            var tail = text == 0 ? (byte)0 : p.ReadUInt8(data, 23 + (int)text);
            if (suffixLength != 0 && tail is (byte)'/' or (byte)':') { suffix++; suffixLength--; }
            var total = prefix + text + suffixLength;
            if (capacity < 0 || (uint)capacity < total + 1) { error = DOS.Error.LineTooLong; return -2; }
            if (!p.IsMapped(output, total + 1)) { error = DOS.Error.BadNumber; return -1; }
            // Move the suffix first: the output may reuse the input path buffer.
            // The prefix is already in place when the output reuses the path.
            var join = prefix + text;
            if (output.Raw + join > path.Raw + suffix)
                for (var i = suffixLength; i != 0; i--)
                    p.WriteUInt8(output, (int)(join + i - 1), p.ReadUInt8(path, (int)(suffix + i - 1)));
            else
                for (var i = 0u; i < suffixLength; i++)
                    p.WriteUInt8(output, (int)(join + i), p.ReadUInt8(path, (int)(suffix + i)));
            if (output != path)
                for (var i = 0u; i < prefix; i++) p.WriteUInt8(output, (int)i, p.ReadUInt8(path, (int)i));
            for (var i = 0u; i < text; i++) p.WriteUInt8(output, (int)(prefix + i), p.ReadUInt8(data, 24 + (int)i));
            p.WriteUInt8(output, (int)total, 0);
            return (int)total;
        }
        error = DOS.Error.ObjectWrongType;
        return -1;
    }
}
