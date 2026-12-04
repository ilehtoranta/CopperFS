using Amiga;

namespace CopperFS.Kickstart.Tests;

// Recycling on SFS volumes formatted by SmartFilesystem 1.279 (whose format
// enables .recycled). Purge writes and deletes 5 MiB files more times than
// the 16 MiB volume could hold if deleted files were never reclaimed. Names
// deletes the same name repeatedly and counts what .recycled keeps.
public static class SfsRecycleProbe
{
    public static int SfsFormat() => Run(2, 0);
    public static int SfsPurge() => Run(2, 1);
    public static int SfsNames() => Run(2, 2);
    public static int Sfs2Format() => Run(3, 0);
    public static int Sfs2Purge() => Run(3, 1);
    public static int Sfs2Names() => Run(3, 2);

    private static void Put(APTR d, int index, uint value) => APTR.WriteUInt32(d, index * 4, value);

    private static uint Recycled(APTR fib)
    {
        var bin = DOS.Lock("SEQ0:.recycled", DOS.LockMode.Shared);
        if (!bin.HasValue) return 0xFFFFFFFF;
        uint count = 0;
        if (DOS.Examine(bin.Value, fib) != 0) while (DOS.ExNext(bin.Value, fib) != 0) count++;
        DOS.UnLock(bin.Value);
        return count;
    }

    private static uint Free(APTR info)
    {
        var root = DOS.Lock("SEQ0:", DOS.LockMode.Shared);
        if (!root.HasValue) return 0xFFFFFFFF;
        var ok = DOS.Info(root.Value, info) != 0;
        DOS.UnLock(root.Value);
        return ok ? APTR.ReadUInt32(info, 12) - APTR.ReadUInt32(info, 16) : 0xFFFFFFFE;
    }

    private static int Run(uint kind, int phase)
    {
        var library = Exec.OpenLibrary("dos.library", 37);
        if (!library.HasValue) { CorrectnessProbe.Report(250); return 10; }
        DOS.DOSLibraryBase = library.Value;
        APTR.WriteUInt32(Exec.FindTask(CString.FromPointer(0)), 184, uint.MaxValue);
        var control = APTR.FromPointer(Exec.AllocMem(1024, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var fib = APTR.FromPointer(Exec.AllocMem(260, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var info = APTR.FromPointer(Exec.AllocMem(64, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var data = APTR.FromPointer(Exec.AllocMem(65536, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        if (control.IsNull || fib.IsNull || info.IsNull || data.IsNull) { CorrectnessProbe.Report(250); return 11; }
        CorrectnessProbe.Report(200);
        for (var shift = 24; shift >= 0; shift -= 8) CorrectnessProbe.Report((int)(control.Raw >> shift));
        var setup = CorrectnessProbe.Mount(control, kind, classicSfsReservedBlocks: 1);
        if (setup != 0) return CorrectnessProbe.Failed(control, (uint)setup);
        var d = APTR.FromPointer(control.Raw + 512);
        if (phase == 0)
        {
            // BSTR "Rec" for ACTION_FORMAT on the inhibited volume.
            APTR.WriteUInt8(info, 0, 3); APTR.WriteUInt8(info, 1, (byte)'R'); APTR.WriteUInt8(info, 2, (byte)'e'); APTR.WriteUInt8(info, 3, (byte)'c');
            var port = DOS.DeviceProc("SEQ0:");
            if (DOS.Inhibit("SEQ0:", 1) == 0) return CorrectnessProbe.Failed(control, 4);
            var formatted = DOS.DoPkt(port, (int)DosPacketAction.Format, unchecked((int)(info.Raw >> 2)), kind == 2 ? 0x53465300 : 0x53465302, 0, 0, 0);
            Put(d, 0, unchecked((uint)formatted)); Put(d, 1, unchecked((uint)DOS.IoErr()));
            if (DOS.Inhibit("SEQ0:", 0) == 0) return CorrectnessProbe.Failed(control, 5);
            Put(d, 2, Recycled(fib)); Put(d, 3, Free(info));
        }
        else if (phase == 1)
        {
            for (var round = 0; round < 4; round++)
            {
                var file = DOS.Open("SEQ0:Big", DOS.FileMode.NewFile);
                uint written = 0;
                if (file.HasValue)
                {
                    for (var chunk = 0; chunk < 80; chunk++)
                    {
                        var n = DOS.Write(file.Value, data, 65536);
                        if (n != 65536) break;
                        written += 1;
                    }
                    Put(d, round * 5 + 1, DOS.Close(file.Value) != 0 ? 1u : unchecked((uint)DOS.IoErr()));
                }
                Put(d, round * 5, written);
                Put(d, round * 5 + 2, DOS.DeleteFile("SEQ0:Big") != 0 ? 1u : unchecked((uint)DOS.IoErr()));
                Put(d, round * 5 + 3, Recycled(fib));
                Put(d, round * 5 + 4, Free(info) / 512);
            }
        }
        else
        {
            for (var round = 0; round < 12; round++)
            {
                var file = DOS.Open("SEQ0:Same", DOS.FileMode.NewFile);
                if (file.HasValue) { DOS.Write(file.Value, data, 1000); DOS.Close(file.Value); }
                Put(d, round, DOS.DeleteFile("SEQ0:Same") != 0 ? 1u : unchecked((uint)DOS.IoErr()));
            }
            Put(d, 12, Recycled(fib));
        }
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (DOS.Inhibit("SEQ0:", 1) != 0) { CorrectnessProbe.Report(210); return 0; }
            DOS.Delay(10);
        }
        return CorrectnessProbe.Failed(control, 90);
    }
}
