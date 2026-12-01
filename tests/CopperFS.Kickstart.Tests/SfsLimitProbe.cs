using Amiga;

namespace CopperFS.Kickstart.Tests;

// Name-length limits on SFS media. Create makes files whose names have
// 30, 100, 101, 104, 107 and 108 characters; Use locks and deletes each of
// them, so a Use run on an image written by the other handler shows whether
// names the original made can still be opened and deleted.
public static class SfsLimitProbe
{
    private static int Length(int index) => index switch { 0 => 30, 1 => 100, 2 => 101, 3 => 104, 4 => 107, _ => 108 };
    public static int SfsCreate() => Run(2, false);
    public static int SfsUse() => Run(2, true);
    public static int Sfs2Create() => Run(3, false);
    public static int Sfs2Use() => Run(3, true);

    private static void Put(APTR d, int index, uint value) => APTR.WriteUInt32(d, index * 4, value);

    private static void Name(APTR path, int length)
    {
        // "SEQ0:" followed by `length` characters, unique per length.
        APTR.WriteUInt8(path, 0, (byte)'S'); APTR.WriteUInt8(path, 1, (byte)'E'); APTR.WriteUInt8(path, 2, (byte)'Q');
        APTR.WriteUInt8(path, 3, (byte)'0'); APTR.WriteUInt8(path, 4, (byte)':');
        for (var i = 0; i < length; i++) APTR.WriteUInt8(path, 5 + i, (byte)('a' + (i + length) % 26));
        APTR.WriteUInt8(path, 5 + length, 0);
    }

    private static int Run(uint kind, bool use)
    {
        var library = Exec.OpenLibrary("dos.library", 37);
        if (!library.HasValue) { CorrectnessProbe.Report(250); return 10; }
        DOS.DOSLibraryBase = library.Value;
        APTR.WriteUInt32(Exec.FindTask(CString.FromPointer(0)), 184, uint.MaxValue);
        var control = APTR.FromPointer(Exec.AllocMem(1024, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var path = APTR.FromPointer(Exec.AllocMem(256, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        if (control.IsNull || path.IsNull) { CorrectnessProbe.Report(250); return 11; }
        CorrectnessProbe.Report(200);
        for (var shift = 24; shift >= 0; shift -= 8) CorrectnessProbe.Report((int)(control.Raw >> shift));
        var setup = CorrectnessProbe.Mount(control, kind, classicSfsReservedBlocks: 1);
        if (setup != 0) return CorrectnessProbe.Failed(control, (uint)setup);
        var d = APTR.FromPointer(control.Raw + 512);
        for (var i = 0; i < 6; i++)
        {
            Name(path, Length(i));
            var name = CString.FromPointer(path.Raw);
            if (!use)
            {
                var file = DOS.Open(name, DOS.FileMode.NewFile);
                Put(d, i * 2, file.HasValue ? 1u : unchecked((uint)DOS.IoErr()));
                if (file.HasValue) DOS.Close(file.Value);
                var locked = DOS.Lock(name, DOS.LockMode.Shared);
                Put(d, i * 2 + 1, locked.HasValue ? 1u : unchecked((uint)DOS.IoErr()));
                if (locked.HasValue) DOS.UnLock(locked.Value);
            }
            else
            {
                var locked = DOS.Lock(name, DOS.LockMode.Shared);
                Put(d, i * 2, locked.HasValue ? 1u : unchecked((uint)DOS.IoErr()));
                if (locked.HasValue) DOS.UnLock(locked.Value);
                Put(d, i * 2 + 1, DOS.DeleteFile(name) != 0 ? 1u : unchecked((uint)DOS.IoErr()));
            }
        }
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (DOS.Inhibit("SEQ0:", 1) != 0) { CorrectnessProbe.Report(210); return 0; }
            DOS.Delay(10);
        }
        return CorrectnessProbe.Failed(control, 90);
    }
}
