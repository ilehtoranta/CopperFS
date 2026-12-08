using Amiga;

namespace CopperSFS;

public static partial class AmigaSmartFileSystemWriteCore
{
    /// <summary>Longest volume name ACTION_RENAME_DISK accepts (an AmigaDOS volume name).</summary>
    public const uint MaxVolumeNameLength = 30;

    /// <summary>ACTION_RENAME_DISK: the root object's name. The root container
    /// holds only the root record, ahead of the volume counters at its end.</summary>
    public static bool Relabel<T>(ref T p, ref Work w, APTR name, uint length)
        where T : struct, IAmigaWritableFileSystemPlatform
    {
        if (!RelabelName(ref p, name, length)) return Fail(ref w, DOS.Error.InvalidComponentName);
        if (!Prepare(ref p, ref w)) return false;
        var view = ObjectView(ref p, ref w, AmigaSmartFileSystemCore.RootNode, w.Meta, out var at);
        if (view.IsNull) return Fail(ref w, DOS.Error.DiskNotValidated);
        if (!Begin(ref p, ref w)) return false;
        var image = Edit(ref p, ref w, w.RootContainer, ObjectId, w.Meta);
        if (image.IsNull) return false;
        if (!RelabelRecord(ref p, image, w.Data, at, 0, name, length, w.BlockBytes))
            return Fail(ref w, DOS.Error.DiskNotValidated);
        // ReplaceWord kept the checksum; the rewritten words were copied in.
        return PutSealed(ref p, ref w, w.RootContainer, image) && Finish(ref p, ref w);
    }

    internal static bool RelabelName<T>(ref T p, APTR name, uint length) where T : struct, IAmigaGuestMemory
    {
        if (length == 0 || length > MaxVolumeNameLength) return false;
        for (var i = 0; i < length; i++)
        {
            var c = p.ReadUInt8(name, i);
            if (c == 0 || c == ':' || c == '/') return false;
        }
        return true;
    }

    // Rewrite the root record's name (at + 25 + extra), keeping its comment,
    // word by word through ReplaceWord so the block checksum stays valid.
    // scratch receives the new record tail. Fails if another record follows.
    internal static bool RelabelRecord<T>(ref T p, APTR image, APTR scratch, int at, int extra, APTR name, uint length,
        uint blockBytes) where T : struct, IAmigaGuestMemory
    {
        var limit = (int)blockBytes - 36;
        var nameAt = at + 25 + extra;
        var nameEnd = nameAt;
        while (nameEnd < limit && p.ReadUInt8(image, nameEnd) != 0) nameEnd++;
        var commentEnd = nameEnd + 1;
        while (commentEnd < limit && p.ReadUInt8(image, commentEnd) != 0) commentEnd++;
        if (commentEnd >= limit) return false;
        var oldNext = (commentEnd + 2) & ~1;
        if (oldNext + 27 + extra <= limit && p.ReadUInt32(image, oldNext + 4) != 0 && p.ReadUInt8(image, oldNext + 25 + extra) != 0)
            return false;
        var comment = commentEnd - nameEnd - 1;
        var newNext = (nameAt + (int)length + 1 + comment + 2) & ~1;
        if (newNext > limit) return false;
        // Build the new bytes from the start of the name's word to the end of
        // the longer of the two records, in scratch at the same offsets.
        var first = nameAt & ~3;
        var last = ((oldNext > newNext ? oldNext : newNext) + 3) & ~3;
        if (last > limit) last = limit & ~3;
        for (var i = first; i < last; i++) p.WriteUInt8(scratch, i, i < nameAt ? p.ReadUInt8(image, i) : (byte)0);
        for (var i = 0; i < comment; i++) p.WriteUInt8(scratch, nameAt + (int)length + 1 + i, p.ReadUInt8(image, nameEnd + 1 + i));
        for (var i = 0; i < length; i++) p.WriteUInt8(scratch, nameAt + i, p.ReadUInt8(name, i));
        for (var i = first; i < last; i += 4) ReplaceWord(ref p, image, i, p.ReadUInt32(scratch, i));
        return true;
    }
}

public static partial class AmigaSmartFileSystem2WriteCore
{
    /// <summary>ACTION_RENAME_DISK on SFS\2 (see the classic writer).</summary>
    public static bool Relabel<T>(ref T p, ref Work w, APTR name, uint length)
        where T : struct, IAmigaWritableFileSystemPlatform
    {
        if (!AmigaSmartFileSystemWriteCore.RelabelName(ref p, name, length)) return Fail(ref w, DOS.Error.InvalidComponentName);
        if (!Prepare(ref p, ref w) || !Sfs2Layout.Object(ref p, Sfs2Layout.RootNode, w.Meta, out var at))
            return Fail(ref w, DOS.Error.DiskNotValidated);
        if (!Begin(ref p, ref w) || !Sfs2Layout.Object(ref p, Sfs2Layout.RootNode, w.Meta, out at)) return false;
        if (!AmigaSmartFileSystemWriteCore.RelabelRecord(ref p, w.Meta, w.Data, at, 2, name, length, p.BlockBytes))
            return Fail(ref w, DOS.Error.DiskNotValidated);
        return Put(ref p, ref w, p.ReadUInt32(w.Meta, 8), w.Meta) && Finish(ref p, ref w);
    }
}
