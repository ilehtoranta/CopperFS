using Amiga;
using CopperStart.Floppy.Native.Tests;

namespace CopperFS.Kickstart.Tests;

public sealed partial class OriginalHandlerCorrectnessTests
{
    // Kickstart 3.1's own filesystem is the reference for ACTION_INHIBIT:
    // what lookups, opens, reads and existing locks return while inhibited,
    // whether inhibits nest, and what survives the final uninhibit.
    [LinkReferenceFact]
    public async System.Threading.Tasks.Task CopperFfsMatchesKickstartInhibit()
    {
        var handler = Environment.GetEnvironmentVariable("COPPERFS_FFS_HANDLER")!;
        var root = (Environment.GetEnvironmentVariable("COPPERFS_LINK_ARTIFACTS") is { Length: > 0 } configured
            ? configured : Path.Combine(Path.GetTempPath(), "copperfs-link-reference")) + "-inhibit";
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var initial = DosDiskImage.Create(true, includeLargeFile: false, blockCount: 32768,
            firstFileBlock: 2, payload: [1, 2, 3], volumeName: "Inhibit").Bytes;
        var results = new Dictionary<string, uint[]>();
        var images = new Dictionary<string, byte[]>();
        foreach (var arm in new[] { "Rom", "Copper" })
        {
            var label = arm.ToLowerInvariant() + "-inhibit";
            images[arm] = await Run(root, "ffs", label, handler, initial, true, "InhibitProbe::" + arm);
            results[arm] = ProbeData(root, label);
        }
        File.WriteAllText(Path.Combine(root, "inhibit-reference.json"), System.Text.Json.JsonSerializer.Serialize(results, Json));
        Assert.True(results["Rom"].SequenceEqual(results["Copper"]),
            "Differs from Kickstart:\nrom    " + string.Join(",", results["Rom"]) + "\ncopper " + string.Join(",", results["Copper"]));
        Assert.Equal(LinkLayout(images["Rom"]), LinkLayout(images["Copper"]));
    }
}

public static class InhibitProbe
{
    public const int Words = 40;
    public static int Rom() => Run(true);
    public static int Copper() => Run(false);
    // SFS arms: Setup makes Data/Payload (1,2,3); Corrupt destroys both root
    // blocks while inhibited and records what the uninhibit and a lookup see.
    public static int SfsSetup() => Setup(2);
    public static int Sfs() => Run(false, 2);
    public static int SfsCorrupt() => Corrupt(2);
    public static int Sfs2Setup() => Setup(3);
    public static int Sfs2() => Run(false, 3);
    public static int Sfs2Corrupt() => Corrupt(3);

    private static APTR Start(out APTR control, uint kind)
    {
        control = APTR.FromPointer(0);
        var library = Exec.OpenLibrary("dos.library", 37);
        if (!library.HasValue) { CorrectnessProbe.Report(250); return control; }
        DOS.DOSLibraryBase = library.Value;
        APTR.WriteUInt32(Exec.FindTask(CString.FromPointer(0)), 184, uint.MaxValue);
        control = APTR.FromPointer(Exec.AllocMem(1024, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        if (control.IsNull) { CorrectnessProbe.Report(250); return control; }
        CorrectnessProbe.Report(200);
        for (var shift = 24; shift >= 0; shift -= 8) CorrectnessProbe.Report((int)(control.Raw >> shift));
        var setup = CorrectnessProbe.Mount(control, kind, classicSfsReservedBlocks: 1);
        if (setup != 0) { CorrectnessProbe.Failed(control, (uint)setup); return APTR.FromPointer(0); }
        return APTR.FromPointer(control.Raw + 512);
    }

    private static int Finish(APTR control)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (DOS.Inhibit("SEQ0:", 1) != 0) { CorrectnessProbe.Report(210); return 0; }
            DOS.Delay(10);
        }
        return CorrectnessProbe.Failed(control, 90);
    }

    private static int Setup(uint kind)
    {
        var d = Start(out var control, kind);
        if (d.IsNull) return 11;
        var dir = DOS.CreateDir("SEQ0:Data"); if (dir.HasValue) DOS.UnLock(dir.Value);
        var payload = DOS.Open("SEQ0:Data/Payload", DOS.FileMode.NewFile);
        var bytes = APTR.FromPointer(Exec.AllocMem(4, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        if (!payload.HasValue || bytes.IsNull) return CorrectnessProbe.Failed(control, 20);
        APTR.WriteUInt8(bytes, 0, 1); APTR.WriteUInt8(bytes, 1, 2); APTR.WriteUInt8(bytes, 2, 3);
        DOS.Write(payload.Value, bytes, 3); DOS.Close(payload.Value);
        return Finish(control);
    }

    private static int Corrupt(uint kind)
    {
        var d = Start(out var control, kind);
        if (d.IsNull) return 11;
        var replies = Exec.CreateMsgPort();
        var buffer = APTR.FromPointer(Exec.AllocMem(512, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var request = replies.IsNull ? APTR.FromPointer(0) : Exec.CreateIORequest(replies, 48);
        if (buffer.IsNull || request.IsNull ||
            Exec.OpenDevice(CString.FromPointer(CString.ToUInt32("copperhdf.device")), 0, request, 0) != 0)
            return CorrectnessProbe.Failed(control, 12);
        var held = DOS.Lock("SEQ0:Data/Payload", DOS.LockMode.Shared);
        Put(d, 0, unchecked((uint)DOS.Inhibit("SEQ0:", 1)));
        // SFS keeps a root block at each end of the partition (blocks 0 and 32767).
        for (var block = 0u; block < 32768; block += 32767)
        {
            APTR.WriteUInt16(request, 28, 3); // CMD_WRITE
            APTR.WriteUInt32(request, 36, 512); APTR.WriteUInt32(request, 40, buffer.Raw); APTR.WriteUInt32(request, 44, block * 512);
            Exec.DoIO(request);
            Put(d, 1, APTR.ReadUInt8(request, 31));
        }
        APTR.WriteUInt16(request, 28, 4); Exec.DoIO(request); // CMD_UPDATE
        Exec.CloseDevice(request);
        Put(d, 2, unchecked((uint)DOS.Inhibit("SEQ0:", 0))); Error(d, 3);
        TryLock(d, 4);
        if (held.HasValue)
        {
            Put(d, 6, unchecked((uint)DOS.Info(held.Value, buffer)));
            Put(d, 7, APTR.ReadUInt32(buffer, 8)); Put(d, 8, APTR.ReadUInt32(buffer, 24));
            DOS.UnLock(held.Value);
        }
        // A second inhibit and release on the now-invalid disk.
        Put(d, 9, unchecked((uint)DOS.Inhibit("SEQ0:", 1)));
        Put(d, 10, unchecked((uint)DOS.Inhibit("SEQ0:", 0)));
        TryLock(d, 11);
        return Finish(control);
    }

    private static void Put(APTR d, int index, uint value) => APTR.WriteUInt32(d, index * 4, value);
    private static void Error(APTR d, int index) => Put(d, index, unchecked((uint)DOS.IoErr()));

    private static void TryLock(APTR d, int index)
    {
        var locked = DOS.Lock("SEQ0:Data/Payload", DOS.LockMode.Shared);
        Put(d, index, locked.HasValue ? 1u : 0u);
        if (locked.HasValue) DOS.UnLock(locked.Value); else Error(d, index + 1);
    }

    private static int Run(bool rom, uint kind = 1)
    {
        var library = Exec.OpenLibrary("dos.library", 37);
        if (!library.HasValue) { CorrectnessProbe.Report(250); return 10; }
        DOS.DOSLibraryBase = library.Value;
        APTR.WriteUInt32(Exec.FindTask(CString.FromPointer(0)), 184, uint.MaxValue);
        var control = APTR.FromPointer(Exec.AllocMem(1024, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var buffer = APTR.FromPointer(Exec.AllocMem(64, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var fib = APTR.FromPointer(Exec.AllocMem(260, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        if (control.IsNull || buffer.IsNull || fib.IsNull) { CorrectnessProbe.Report(250); return 11; }
        CorrectnessProbe.Report(200);
        for (var shift = 24; shift >= 0; shift -= 8) CorrectnessProbe.Report((int)(control.Raw >> shift));
        var setup = CorrectnessProbe.Mount(control, kind, romFileSystem: rom, classicSfsReservedBlocks: 1);
        if (setup != 0) return CorrectnessProbe.Failed(control, (uint)setup);
        var d = APTR.FromPointer(control.Raw + 512);
        var held = DOS.Lock("SEQ0:Data/Payload", DOS.LockMode.Shared);
        var handle = DOS.Open("SEQ0:Data/Payload", DOS.FileMode.OldFile);
        if (!held.HasValue || !handle.HasValue) return CorrectnessProbe.Failed(control, 20);
        Put(d, 0, unchecked((uint)DOS.Inhibit("SEQ0:", 1)));
        TryLock(d, 1);
        var created = DOS.Open("SEQ0:New", DOS.FileMode.NewFile);
        Put(d, 3, created.HasValue ? 1u : 0u);
        if (created.HasValue) DOS.Close(created.Value); else Error(d, 4);
        { var r = DOS.Read(handle.Value, buffer, 3); Put(d, 5, unchecked((uint)r)); if (r < 0) Error(d, 6); }
        { var r = DOS.Examine(held.Value, fib); Put(d, 7, unchecked((uint)r)); if (r == 0) Error(d, 8); }
        // Info through a lock taken before the inhibit (fib doubles as InfoData).
        { var r = DOS.Info(held.Value, fib); Put(d, 22, unchecked((uint)r)); if (r == 0) Error(d, 25);
          else { Put(d, 23, APTR.ReadUInt32(fib, 8)); Put(d, 24, APTR.ReadUInt32(fib, 24)); } }
        // ACTION_DISK_INFO needs no lock.
        { var r = DOS.DoPkt(DOS.DeviceProc("SEQ0:"), (int)DosPacketAction.DiskInfo, unchecked((int)(fib.Raw >> 2)), 0, 0, 0, 0);
          Put(d, 26, unchecked((uint)r)); if (r == 0) Error(d, 29);
          else { Put(d, 27, APTR.ReadUInt32(fib, 8)); Put(d, 28, APTR.ReadUInt32(fib, 24));
                 for (var i = 0; i < 9; i++) if (i != 2 && i != 6 && i != 7) Put(d, 30 + i, APTR.ReadUInt32(fib, i * 4));
                 Put(d, 39, APTR.ReadUInt32(fib, 28) == 0 ? 1u : 0u); } }
        // A second inhibit and a single release: is the volume still inhibited?
        Put(d, 9, unchecked((uint)DOS.Inhibit("SEQ0:", 1)));
        Put(d, 10, unchecked((uint)DOS.Inhibit("SEQ0:", 0)));
        TryLock(d, 11);
        Put(d, 13, unchecked((uint)DOS.Inhibit("SEQ0:", 0)));
        TryLock(d, 14);
        // Objects from before the inhibit, on the same unchanged disk.
        { var r = DOS.Examine(held.Value, fib); Put(d, 16, unchecked((uint)r)); if (r == 0) Error(d, 17); }
        { var r = DOS.Seek(handle.Value, 0, -1); Put(d, 18, unchecked((uint)r)); }
        { var r = DOS.Read(handle.Value, buffer, 3); Put(d, 19, unchecked((uint)r)); if (r < 0) Error(d, 20); }
        Put(d, 21, APTR.ReadUInt8(buffer, 0) == 1 && APTR.ReadUInt8(buffer, 2) == 3 ? 1u : 0u);
        DOS.UnLock(held.Value); DOS.Close(handle.Value);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (DOS.Inhibit("SEQ0:", 1) != 0) { CorrectnessProbe.Report(210); return 0; }
            DOS.Delay(10);
        }
        return CorrectnessProbe.Failed(control, 90);
    }
}
