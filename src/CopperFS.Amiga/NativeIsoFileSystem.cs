#if COPPERSTART_CD32_EXTENSION
using Amiga;
using CopperIso9660;

namespace CopperStart.Dos;

/// <summary>Serialized read-only DOS packet service for one mounted ISO volume.</summary>
public static class NativeIsoFileSystem
{
    public const uint DosType = 0x43443031; // CD01
    public const int DosTypeOffset = 20, PortOffset = 24, VolumeOffset = 28;
    private const int SectorCount = 8, Scratch = 12, FirstObject = 16, Root = 32;
    private const int NodeSector = 0, NodeLength = 4, NodeFlags = 8;
    private const int NodeParent = 12, NodeRefs = 16, NodeName = 20;
    private const uint NodeBytes = 128;
    public const uint StateBytes = Root + NodeBytes;
    private const int ObjectLink = 0, ObjectNode = 4, ObjectFile = 8, ObjectPosition = 12, ObjectLock = 16;
    private const uint ObjectBytes = ObjectLock + 20;
    private const int LockKey = ObjectLock + 4, LockAccess = ObjectLock + 8;
    private const int LockPort = ObjectLock + 12, LockVolume = ObjectLock + 16;
    private const uint Shared = unchecked((uint)-2);
    private const uint Yes = uint.MaxValue;

    public static void Initialize(APTR state, uint scratch, in IsoVolume volume, APTR label)
    {
        Write(state, SectorCount, volume.SectorCount);
        Write(state, Scratch, scratch);
        Write(state, DosTypeOffset, DosType);
        var root = At(state, Root);
        WriteExtent(root, in volume.Root);
        uint length = 0;
        while (length < 32 && APTR.ReadUInt8(label, (int)length) != 0) length++;
        while (length != 0 && APTR.ReadUInt8(label, (int)length - 1) == (byte)' ') length--;
        if (length == 0)
        {
            APTR.WriteUInt8(root, NodeName, 3);
            APTR.WriteUInt8(root, NodeName + 1, (byte)'C');
            APTR.WriteUInt8(root, NodeName + 2, (byte)'D');
            APTR.WriteUInt8(root, NodeName + 3, (byte)'0');
        }
        else
            WriteName(root, label, length);
    }

    public static APTR Label(APTR state) => At(state, Root + NodeName + 1);

    public static uint Run<T>(APTR state, ref T io) where T : struct, IIso9660Platform
    {
        var port = Pointer(state, PortOffset);
        while (true)
        {
            global::Amiga.Exec.WaitPort(port.Raw);
            var message = APTR.FromPointer(global::Amiga.Exec.GetMsg(port.Raw));
            if (message.IsNull) continue;
            var packet = Pointer(message, NativeExecFieldCodec.NodeNameOffset);
            if (packet.IsNull) continue;
            var reply = Pointer(packet, NativeDosPacketFieldCodec.PortOffset);
            var result = Dispatch(state, packet, ref io, out var error);
            Write(packet, NativeDosPacketFieldCodec.Result1Offset, result);
            Write(packet, NativeDosPacketFieldCodec.Result2Offset, (uint)error);
            Write(packet, NativeDosPacketFieldCodec.PortOffset, port.Raw);
            global::Amiga.Exec.PutMsg(reply, message);
        }
    }

    private static uint Dispatch<T>(APTR state, APTR packet, ref T io, out DOS.Error error)
        where T : struct, IIso9660Platform
    {
        error = DOS.Error.None;
        var action = (DosPacketAction)Read(packet, NativeDosPacketFieldCodec.TypeOffset);
        var a = Read(packet, NativeDosPacketFieldCodec.Argument1Offset);
        var b = Read(packet, NativeDosPacketFieldCodec.Argument2Offset);
        var c = Read(packet, NativeDosPacketFieldCodec.Argument3Offset);
        switch (action)
        {
            case DosPacketAction.LocateObject:
            case DosPacketAction.FindInput:
            {
                bool file = action == DosPacketAction.FindInput;
                uint access = file || c == 0 ? Shared : c;
                if (access != Shared && access != Yes) { error = DOS.Error.BadNumber; return 0; }
                var baseNode = FromLock(state, file ? b : a);
                if (baseNode.IsNull) { error = DOS.Error.InvalidLock; return 0; }
                var name = APTR.FromPointer((file ? c : b) << 2);
                var node = Resolve(state, baseNode, name, ref io, out error);
                if (node.IsNull) return 0;
                if (file && Extent(node).IsDirectory)
                {
                    ReleaseNode(state, node);
                    error = DOS.Error.ObjectWrongType;
                    return 0;
                }
                var opened = Open(state, node, file, access, out error);
                ReleaseNode(state, node);
                if (opened.IsNull) return 0;
                if (!file) return (opened.Raw + ObjectLock) >> 2;
                var handle = APTR.FromPointer(a << 2);
                Write(handle, NativeDosFileHandleFieldCodec.PortOffset, Read(state, PortOffset));
                Write(handle, NativeDosFileHandleFieldCodec.Argument1Offset, opened.Raw);
                return Yes;
            }
            case DosPacketAction.FreeLock:
            case DosPacketAction.End:
            {
                if (a == 0 && action == DosPacketAction.FreeLock) return Yes;
                var obj = Object(state, a, action == DosPacketAction.End);
                if (obj.IsNull) { error = DOS.Error.InvalidLock; return 0; }
                Close(state, obj);
                return Yes;
            }
            case DosPacketAction.Read:
            case DosPacketAction.Seek:
            {
                var obj = Object(state, a, true);
                if (obj.IsNull) { error = DOS.Error.InvalidLock; return Yes; }
                var file = Extent(Pointer(obj, ObjectNode));
                uint position = Read(obj, ObjectPosition);
                if (action == DosPacketAction.Seek)
                {
                    if (!AmigaFilePositionCore.Offset64(position, file.Length, (b & 0x80000000) == 0 ? 0u : Yes,
                        b, unchecked((int)c), file.Length, out var next))
                    { error = DOS.Error.SeekError; return Yes; }
                    Write(obj, ObjectPosition, (uint)next);
                    return position;
                }
                var volume = Volume(state);
                var result = Iso9660.Read(ref io, in volume, in file, position, b, c, Read(state, Scratch), out var actual);
                Write(obj, ObjectPosition, position + actual);
                error = Error(result);
                return result == IsoResult.Ok || actual != 0 ? actual : Yes;
            }
            case DosPacketAction.CopyDirectory:
            case DosPacketAction.CopyDirectoryFromFileHandle:
            case DosPacketAction.Parent:
            case DosPacketAction.ParentFileHandle:
            {
                var node = action is DosPacketAction.CopyDirectoryFromFileHandle or DosPacketAction.ParentFileHandle
                    ? FromFile(state, a) : FromLock(state, a);
                if (node.IsNull) { error = DOS.Error.InvalidLock; return 0; }
                if (action is DosPacketAction.Parent or DosPacketAction.ParentFileHandle)
                    node = Pointer(node, NodeParent);
                if (node.IsNull) return 0;
                var copy = Open(state, node, false, Shared, out error);
                return copy.IsNull ? 0 : (copy.Raw + ObjectLock) >> 2;
            }
            case DosPacketAction.ExamineObject:
            case DosPacketAction.ExamineFileHandle:
            case DosPacketAction.ExamineNext:
            {
                var node = action == DosPacketAction.ExamineFileHandle ? FromFile(state, a) : FromLock(state, a);
                if (node.IsNull) { error = DOS.Error.InvalidLock; return 0; }
                var fib = APTR.FromPointer(b << 2);
                var entry = Extent(node);
                if (action != DosPacketAction.ExamineNext)
                {
                    FillInfo(fib, in entry, At(node, NodeName + 1), APTR.ReadUInt8(node, NodeName), 0);
                    return Yes;
                }
                var volume = Volume(state);
                uint cursor = Read(fib, FileInfoBlock.DiskKeyOffset);
                var result = Iso9660.Next(ref io, in volume, in entry, Read(state, Scratch), ref cursor,
                    out var child, out var name, out var length);
                error = Error(result);
                if (result != IsoResult.Ok) return 0;
                FillInfo(fib, in child, APTR.FromPointer(name), Iso9660.DisplayNameLength(ref io, name, length), cursor);
                return Yes;
            }
            case DosPacketAction.SameLock:
            {
                var first = FromLock(state, a);
                var second = FromLock(state, b);
                if (first.IsNull || second.IsNull) { error = DOS.Error.InvalidLock; return Yes; }
                return Same(first, second) ? 0u : 1u;
            }
            case DosPacketAction.CurrentVolume:
                return Read(state, VolumeOffset) >> 2;
            case DosPacketAction.IsFileSystem:
            case DosPacketAction.Flush:
                return Yes;
            case DosPacketAction.Info:
            case DosPacketAction.DiskInfo:
            {
                var info = APTR.FromPointer((action == DosPacketAction.Info ? b : a) << 2);
                for (int offset = 0; offset < 36; offset += 4) Write(info, offset, 0);
                Write(info, 8, 80); // ID_WRITE_PROTECTED
                Write(info, 12, Read(state, SectorCount));
                Write(info, 16, Read(state, SectorCount));
                Write(info, 20, Iso9660.SectorBytes);
                Write(info, 24, DosType);
                Write(info, 28, Read(state, VolumeOffset) >> 2);
                return Yes;
            }
            case DosPacketAction.FindOutput:
            case DosPacketAction.FindUpdate:
            case DosPacketAction.Write:
            case DosPacketAction.DeleteObject:
            case DosPacketAction.CreateDirectory:
            case DosPacketAction.RenameObject:
            case DosPacketAction.SetProtection:
            case DosPacketAction.SetComment:
            case DosPacketAction.SetDate:
            case DosPacketAction.SetFileSize:
                error = DOS.Error.DiskWriteProtected;
                return action is DosPacketAction.Write or DosPacketAction.SetFileSize ? Yes : 0;
            default:
                error = DOS.Error.ActionNotKnown;
                return 0;
        }
    }

    private static APTR Resolve<T>(APTR state, APTR startNode, APTR name, ref T io, out DOS.Error error)
        where T : struct, IIso9660Platform
    {
        var node = startNode;
        var volume = Volume(state);
        uint length = APTR.ReadUInt8(name, 0);
        uint index = 0;
        error = DOS.Error.None;
        RetainNode(state, node);
        while (index < length)
        {
            if (APTR.ReadUInt8(name, 1 + (int)index) == (byte)'/')
            {
                var parent = Pointer(node, NodeParent);
                if (parent.IsNull) break;
                RetainNode(state, parent);
                ReleaseNode(state, node);
                node = parent;
                index++;
                continue;
            }
            uint first = index;
            do { index++; }
            while (index < length && APTR.ReadUInt8(name, 1 + (int)index) != (byte)'/');
            var directory = Extent(node);
            var result = Iso9660.FindEntry(ref io, in volume, in directory, Read(state, Scratch),
                name.Raw + 1 + first, index - first, out var child, out var diskName, out var diskLength);
            if (result != IsoResult.Ok) { error = Error(result); break; }
            var next = global::Amiga.Exec.AllocMem(NodeBytes, global::Amiga.Exec.MemoryFlags.Public | global::Amiga.Exec.MemoryFlags.Clear);
            if (next.IsNull) { error = DOS.Error.NoFreeStore; break; }
            WriteExtent(next, in child);
            Write(next, NodeParent, node.Raw);
            Write(next, NodeRefs, 1);
            WriteName(next, APTR.FromPointer(diskName), Iso9660.DisplayNameLength(ref io, diskName, diskLength));
            node = next;
            if (index < length) index++;
        }
        if (index == length && error == DOS.Error.None) return node;
        if (error == DOS.Error.None) error = DOS.Error.ObjectNotFound;
        ReleaseNode(state, node);
        return APTR.Null;
    }

    private static APTR Open(APTR state, APTR node, bool file, uint access, out DOS.Error error)
    {
        error = DOS.Error.None;
        for (var previous = Pointer(state, FirstObject); previous.IsNotNull; previous = Pointer(previous, ObjectLink))
        {
            if ((access == Yes || Read(previous, LockAccess) == Yes) && Same(node, Pointer(previous, ObjectNode)))
            { error = DOS.Error.ObjectInUse; return APTR.Null; }
        }
        var obj = global::Amiga.Exec.AllocMem(ObjectBytes, global::Amiga.Exec.MemoryFlags.Public | global::Amiga.Exec.MemoryFlags.Clear);
        if (obj.IsNull) { error = DOS.Error.NoFreeStore; return obj; }
        RetainNode(state, node);
        Write(obj, ObjectLink, Read(state, FirstObject));
        Write(obj, ObjectNode, node.Raw);
        Write(obj, ObjectFile, file ? 1u : 0u);
        Write(obj, LockKey, Read(node, NodeSector));
        Write(obj, LockAccess, access);
        Write(obj, LockPort, Read(state, PortOffset));
        Write(obj, LockVolume, Read(state, VolumeOffset) >> 2);
        Write(state, FirstObject, obj.Raw);
        return obj;
    }

    private static void Close(APTR state, APTR obj)
    {
        var link = At(state, FirstObject);
        while (Pointer(link, 0) != obj) link = Pointer(link, 0);
        Write(link, 0, Read(obj, ObjectLink));
        ReleaseNode(state, Pointer(obj, ObjectNode));
        global::Amiga.Exec.FreeMem(obj.Raw, ObjectBytes);
    }

    private static APTR Object(APTR state, uint token, bool file)
    {
        for (var obj = Pointer(state, FirstObject); obj.IsNotNull; obj = Pointer(obj, ObjectLink))
            if ((file ? obj.Raw : (obj.Raw + ObjectLock) >> 2) == token && Read(obj, ObjectFile) == (file ? 1u : 0u))
                return obj;
        return APTR.Null;
    }

    private static APTR FromFile(APTR state, uint token)
    {
        var obj = Object(state, token, true);
        return obj.IsNull ? obj : Pointer(obj, ObjectNode);
    }

    private static APTR FromLock(APTR state, uint token)
    {
        if (token == 0) return At(state, Root);
        var obj = Object(state, token, false);
        return obj.IsNull ? obj : Pointer(obj, ObjectNode);
    }

    private static bool Same(APTR first, APTR second)
    {
        uint length = APTR.ReadUInt8(first, NodeName);
        if (Read(first, NodeSector) != Read(second, NodeSector) || Read(first, NodeLength) != Read(second, NodeLength) ||
            length != APTR.ReadUInt8(second, NodeName))
            return false;
        for (int i = 1; i <= length; i++)
            if (APTR.ReadUInt8(first, NodeName + i) != APTR.ReadUInt8(second, NodeName + i)) return false;
        var parent1 = Pointer(first, NodeParent);
        var parent2 = Pointer(second, NodeParent);
        if (parent1.IsNull || parent2.IsNull) return parent1 == parent2;
        return Read(parent1, NodeSector) == Read(parent2, NodeSector);
    }

    private static void RetainNode(APTR state, APTR node)
    {
        if (node != At(state, Root)) Write(node, NodeRefs, Read(node, NodeRefs) + 1);
    }

    private static void ReleaseNode(APTR state, APTR first)
    {
        var node = first;
        while (node != At(state, Root))
        {
            uint refs = Read(node, NodeRefs) - 1;
            if (refs != 0) { Write(node, NodeRefs, refs); return; }
            var parent = Pointer(node, NodeParent);
            global::Amiga.Exec.FreeMem(node.Raw, NodeBytes);
            node = parent;
        }
    }

    private static void WriteName(APTR node, APTR name, uint length)
    {
        if (length > 106) length = 106;
        APTR.WriteUInt8(node, NodeName, (byte)length);
        for (int i = 0; i < length; i++) APTR.WriteUInt8(node, NodeName + 1 + i, APTR.ReadUInt8(name, i));
        APTR.WriteUInt8(node, NodeName + 1 + (int)length, 0);
    }

    private static void FillInfo(APTR fib, in IsoExtent extent, APTR name, uint length, uint cursor)
    {
        for (int offset = 0; offset < FileInfoBlock.SizeInBytes; offset += 4) Write(fib, offset, 0);
        uint kind = extent.IsDirectory ? 2u : unchecked((uint)-3);
        if (length > 106) length = 106;
        Write(fib, FileInfoBlock.DiskKeyOffset, cursor);
        Write(fib, FileInfoBlock.DirEntryTypeOffset, kind);
        APTR.WriteUInt8(fib, FileInfoBlock.FileNameOffset, (byte)length);
        for (int i = 0; i < length; i++)
            APTR.WriteUInt8(fib, FileInfoBlock.FileNameOffset + 1 + i, APTR.ReadUInt8(name, i));
        Write(fib, FileInfoBlock.ProtectionOffset, 5); // write and delete denied
        Write(fib, 120, kind);
        Write(fib, FileInfoBlock.SizeOffset, extent.IsDirectory ? 0 : extent.Length);
        Write(fib, 128, extent.Length / Iso9660.SectorBytes + (extent.Length % Iso9660.SectorBytes == 0 ? 0u : 1u));
    }

    private static IsoVolume Volume(APTR state) => new(Read(state, SectorCount), Extent(At(state, Root)));
    private static IsoExtent Extent(APTR node) => new(Read(node, NodeSector), Read(node, NodeLength), (byte)Read(node, NodeFlags));
    private static void WriteExtent(APTR node, in IsoExtent extent)
    {
        Write(node, NodeSector, extent.Sector);
        Write(node, NodeLength, extent.Length);
        Write(node, NodeFlags, extent.Flags);
    }

    private static DOS.Error Error(IsoResult result) => result switch
    {
        IsoResult.Ok => DOS.Error.None,
        IsoResult.End => DOS.Error.NoMoreEntries,
        IsoResult.NotFound => DOS.Error.ObjectNotFound,
        IsoResult.WrongType => DOS.Error.ObjectWrongType,
        _ => DOS.Error.DiskNotValidated
    };

    private static APTR At(APTR address, int offset) => APTR.FromPointer(address.Raw + (uint)offset);
    private static APTR Pointer(APTR address, int offset) => APTR.FromPointer(Read(address, offset));
    private static uint Read(APTR address, int offset) => APTR.ReadUInt32(address, offset);
    private static void Write(APTR address, int offset, uint value) => APTR.WriteUInt32(address, offset, value);
}
#endif
