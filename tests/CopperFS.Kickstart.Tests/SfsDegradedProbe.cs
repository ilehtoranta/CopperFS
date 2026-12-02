using Amiga;

namespace CopperFS.Kickstart.Tests;

// Reads while the device refuses every write: a file is accepted, its timer
// commit fails, and the volume is then read (existing and accepted files)
// before the device recovers. Marks 227/228 switch the FailingDevice.
public static class SfsDegradedProbe
{
    public static int Sfs() => Run(2);
    public static int Sfs2() => Run(3);

    private static void Put(APTR d, int index, uint value) => APTR.WriteUInt32(d, index * 4, value);

    private static uint ReadAll(CString name, APTR buffer, int expected)
    {
        var file = DOS.Open(name, DOS.FileMode.OldFile);
        if (!file.HasValue) return 0x10000u | unchecked((uint)DOS.IoErr());
        var read = DOS.Read(file.Value, buffer, 4096);
        DOS.Close(file.Value);
        if (read != expected) return 0x20000u | unchecked((uint)read);
        for (var i = 0; i < expected; i++) if (APTR.ReadUInt8(buffer, i) != (byte)(i * 5 + 1)) return 0x30000u;
        return 1;
    }

    private static uint WriteFile(CString name, APTR buffer, int bytes)
    {
        for (var i = 0; i < bytes; i++) APTR.WriteUInt8(buffer, i, (byte)(i * 5 + 1));
        var file = DOS.Open(name, DOS.FileMode.NewFile);
        if (!file.HasValue) return 0x10000u | unchecked((uint)DOS.IoErr());
        var written = DOS.Write(file.Value, buffer, bytes);
        var closed = DOS.Close(file.Value);
        return written == bytes && closed != 0 ? 1u : 0x20000u | unchecked((uint)DOS.IoErr());
    }

    private static int Run(uint kind)
    {
        var library = Exec.OpenLibrary("dos.library", 37);
        if (!library.HasValue) { CorrectnessProbe.Report(250); return 10; }
        DOS.DOSLibraryBase = library.Value;
        APTR.WriteUInt32(Exec.FindTask(CString.FromPointer(0)), 184, uint.MaxValue);
        var control = APTR.FromPointer(Exec.AllocMem(1024, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var buffer = APTR.FromPointer(Exec.AllocMem(4096, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var info = APTR.FromPointer(Exec.AllocMem(64, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        if (control.IsNull || buffer.IsNull || info.IsNull) { CorrectnessProbe.Report(250); return 11; }
        CorrectnessProbe.Report(200);
        for (var shift = 24; shift >= 0; shift -= 8) CorrectnessProbe.Report((int)(control.Raw >> shift));
        var setup = CorrectnessProbe.Mount(control, kind, classicSfsReservedBlocks: 1);
        if (setup != 0) return CorrectnessProbe.Failed(control, (uint)setup);
        var d = APTR.FromPointer(control.Raw + 512);
        Put(d, 0, WriteFile(CString.FromLiteral("SEQ0:Kept"), buffer, 2000));
        DOS.Delay(300);
        CorrectnessProbe.Report(227);
        Put(d, 1, WriteFile(CString.FromLiteral("SEQ0:Pending"), buffer, 100));
        DOS.Delay(300); // the timer commit fails
        Put(d, 2, ReadAll(CString.FromLiteral("SEQ0:Kept"), buffer, 2000));
        Put(d, 3, ReadAll(CString.FromLiteral("SEQ0:Pending"), buffer, 100));
        var root = DOS.Lock("SEQ0:", DOS.LockMode.Shared);
        Put(d, 4, root.HasValue ? 1u : unchecked((uint)DOS.IoErr()));
        if (root.HasValue)
        {
            Put(d, 5, DOS.Info(root.Value, info) != 0 ? APTR.ReadUInt32(info, 8) : 0xFFFE0000u | unchecked((uint)DOS.IoErr()));
            DOS.UnLock(root.Value);
        }
        var blocked = DOS.Open("SEQ0:Blocked", DOS.FileMode.NewFile);
        Put(d, 6, blocked.HasValue ? 1u : unchecked((uint)DOS.IoErr()));
        if (blocked.HasValue) DOS.Close(blocked.Value);
        CorrectnessProbe.Report(228);
        DOS.Delay(300);
        Put(d, 7, WriteFile(CString.FromLiteral("SEQ0:After"), buffer, 100));
        Put(d, 8, ReadAll(CString.FromLiteral("SEQ0:Pending"), buffer, 100));
        Put(d, 9, ReadAll(CString.FromLiteral("SEQ0:Kept"), buffer, 2000));
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (DOS.Inhibit("SEQ0:", 1) != 0) { CorrectnessProbe.Report(210); return 0; }
            DOS.Delay(10);
        }
        return CorrectnessProbe.Failed(control, 90);
    }
}
