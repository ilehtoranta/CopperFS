using Amiga;

namespace CopperFS.Kickstart.Tests;

// A process that allows requesters (pr_WindowPtr 0) flushes a buffered file
// while every device write fails. CopperSFS retries the write once, then puts
// up "Volume ... has a read/write error"; the host answers it (Retry after
// the device recovers, or Cancel). Mark 232 starts the write failures.
public static class SfsRequesterProbe
{
    public static int Sfs() => Run(2);
    public static int Sfs2() => Run(3);

    private static void Put(APTR d, int index, uint value) => APTR.WriteUInt32(d, index * 4, value);

    private static uint WriteFile(CString name, APTR buffer, int bytes)
    {
        for (var i = 0; i < bytes; i++) APTR.WriteUInt8(buffer, i, (byte)(i * 7 + 2));
        var file = DOS.Open(name, DOS.FileMode.NewFile);
        if (!file.HasValue) return 0x10000u | unchecked((uint)DOS.IoErr());
        var written = DOS.Write(file.Value, buffer, bytes);
        var writeError = written == bytes ? 0u : 0x20000u | unchecked((uint)DOS.IoErr());
        var closed = DOS.Close(file.Value);
        if (writeError != 0) return writeError;
        return closed != 0 ? 1u : 0x40000u | unchecked((uint)DOS.IoErr());
    }

    private static uint ReadBack(CString name, APTR buffer, int bytes)
    {
        var file = DOS.Open(name, DOS.FileMode.OldFile);
        if (!file.HasValue) return 0x10000u | unchecked((uint)DOS.IoErr());
        var read = DOS.Read(file.Value, buffer, 4096);
        DOS.Close(file.Value);
        if (read != bytes) return 0x20000u | unchecked((uint)read);
        for (var i = 0; i < bytes; i++) if (APTR.ReadUInt8(buffer, i) != (byte)(i * 7 + 2)) return 0x30000u;
        return 1;
    }

    private static int Run(uint kind)
    {
        var library = Exec.OpenLibrary("dos.library", 37);
        if (!library.HasValue) { CorrectnessProbe.Report(250); return 10; }
        DOS.DOSLibraryBase = library.Value;
        var self = Exec.FindTask(CString.FromPointer(0));
        APTR.WriteUInt32(self, 184, uint.MaxValue);
        var control = APTR.FromPointer(Exec.AllocMem(1024, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var buffer = APTR.FromPointer(Exec.AllocMem(4096, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        if (control.IsNull || buffer.IsNull) { CorrectnessProbe.Report(250); return 11; }
        CorrectnessProbe.Report(200);
        for (var shift = 24; shift >= 0; shift -= 8) CorrectnessProbe.Report((int)(control.Raw >> shift));
        var setup = CorrectnessProbe.Mount(control, kind, classicSfsReservedBlocks: 1);
        if (setup != 0) return CorrectnessProbe.Failed(control, (uint)setup);
        var d = APTR.FromPointer(control.Raw + 512);
        var port = DOS.DeviceProc("SEQ0:");
        Put(d, 0, WriteFile(CString.FromLiteral("SEQ0:Base"), buffer, 1000));
        Put(d, 1, DOS.DoPkt(port, (int)DosPacketAction.Flush, 0, 0, 0, 0, 0) != 0 ? 1u : unchecked((uint)DOS.IoErr()));
        // From here requesters may appear on the default public screen. The
        // file is written while writes fail: whichever packet first needs the
        // device (Close on SFS, the flush on SFS2) asks.
        APTR.WriteUInt32(self, 184, 0);
        CorrectnessProbe.Report(232);
        Put(d, 2, WriteFile(CString.FromLiteral("SEQ0:Asked"), buffer, 1500));
        Put(d, 3, DOS.DoPkt(port, (int)DosPacketAction.Flush, 0, 0, 0, 0, 0) != 0 ? 1u : unchecked((uint)DOS.IoErr()));
        APTR.WriteUInt32(self, 184, uint.MaxValue);
        CorrectnessProbe.Report(228);
        Put(d, 4, DOS.DoPkt(port, (int)DosPacketAction.Flush, 0, 0, 0, 0, 0) != 0 ? 1u : unchecked((uint)DOS.IoErr()));
        Put(d, 5, ReadBack(CString.FromLiteral("SEQ0:Asked"), buffer, 1500));
        Put(d, 6, ReadBack(CString.FromLiteral("SEQ0:Base"), buffer, 1000));
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (DOS.Inhibit("SEQ0:", 1) != 0) { CorrectnessProbe.Report(210); return 0; }
            DOS.Delay(10);
        }
        return CorrectnessProbe.Failed(control, 90);
    }
}
