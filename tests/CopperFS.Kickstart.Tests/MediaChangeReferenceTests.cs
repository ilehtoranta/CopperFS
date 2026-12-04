using Amiga;

namespace CopperFS.Kickstart.Tests;

public sealed partial class OriginalHandlerCorrectnessTests
{
    // copperhdf.device media changes as a guest sees them: TD_CHANGENUM and
    // TD_CHANGESTATE before, during and after the host swaps the medium, and
    // what CMD_READ returns with no medium and with the new one (MediaChangeProbe).
    [LinkReferenceFact]
    public async System.Threading.Tasks.Task CopperHdfReportsMediaChanges()
    {
        var root = (Environment.GetEnvironmentVariable("COPPERFS_LINK_ARTIFACTS") is { Length: > 0 } configured
            ? configured : Path.Combine(Path.GetTempPath(), "copperfs-link-reference")) + "-mediachange";
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        var second = Path.Combine(root, "disk-b.hdf");
        var image = new byte[32768 * 512];
        image.AsSpan(0, 4).Fill(0x5A);
        File.WriteAllBytes(second, image);
        var device = new SwappingDevice(second);
        await Run(root, "ffs", "copper", Environment.GetEnvironmentVariable("COPPERFS_FFS_HANDLER")!, new byte[32768 * 512], true,
            "MediaChangeProbe::Run", storage: device, observe: (mark, _, _, _, _) => { if (mark is 240 or 241) device.Mark = mark; });
        var data = ProbeData(root, "copper").Take(9).ToArray();
        output.WriteLine("media change: " + string.Join(",", data));
        // Present (count 0), ejected (count 1, no disk, read refused with
        // TDERR_DiskChanged), then disk B (count 2, present, readable).
        Assert.Equal(new uint[] { 0, 0, 1, 1, 29, 2, 0, 0, 0x5A5A5A5A }, data);
    }

    private sealed class SwappingDevice(string second) : WritableHook
    {
        public int Mark;
        private int handled;
        public override void Frame(CopperMod.Amiga.Lightweight.LightweightA500Machine machine)
        {
            if (Mark == handled) return;
            handled = Mark;
            if (Mark == 240) machine.EjectHardfileMedia(0);
            else machine.InsertHardfileMedia(new CopperDisk.AmigaHardfileConfiguration(0, second, readOnly: false)
                { ExposeBootNode = false, IoHook = this });
        }
    }
}

public static class MediaChangeProbe
{
    private static void Put(APTR d, int index, uint value) => APTR.WriteUInt32(d, index * 4, value);

    private static uint Command(APTR request, ushort command, APTR buffer)
    {
        APTR.WriteUInt16(request, 28, command);
        APTR.WriteUInt32(request, 32, 0);
        APTR.WriteUInt32(request, 36, 512); APTR.WriteUInt32(request, 40, buffer.Raw); APTR.WriteUInt32(request, 44, 0);
        Exec.DoIO(request);
        return APTR.ReadUInt8(request, 31) != 0 ? APTR.ReadUInt8(request, 31) : APTR.ReadUInt32(request, 32);
    }

    // Wait (in emulated frames) for TD_CHANGESTATE to report `state`.
    private static void AwaitState(APTR request, APTR buffer, uint state)
    {
        for (var attempt = 0; attempt < 50 && Command(request, 14, buffer) != state; attempt++) DOS.Delay(1);
    }

    public static int Run()
    {
        var library = Exec.OpenLibrary("dos.library", 37);
        if (!library.HasValue) { CorrectnessProbe.Report(250); return 10; }
        DOS.DOSLibraryBase = library.Value;
        var control = APTR.FromPointer(Exec.AllocMem(1024, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var buffer = APTR.FromPointer(Exec.AllocMem(512, Exec.MemoryFlags.Public | Exec.MemoryFlags.Clear));
        var replies = Exec.CreateMsgPort();
        if (control.IsNull || buffer.IsNull || replies.IsNull) { CorrectnessProbe.Report(250); return 11; }
        var request = Exec.CreateIORequest(replies, 48);
        if (request.IsNull || Exec.OpenDevice(CString.FromPointer(CString.ToUInt32("copperhdf.device")), 0, request, 0) != 0)
        { CorrectnessProbe.Report(250); return 12; }
        CorrectnessProbe.Report(200);
        for (var shift = 24; shift >= 0; shift -= 8) CorrectnessProbe.Report((int)(control.Raw >> shift));
        var d = APTR.FromPointer(control.Raw + 512);
        Put(d, 0, Command(request, 13, buffer)); // TD_CHANGENUM
        Put(d, 1, Command(request, 14, buffer)); // TD_CHANGESTATE
        CorrectnessProbe.Report(240);            // host ejects
        AwaitState(request, buffer, 1);
        Put(d, 2, Command(request, 13, buffer));
        Put(d, 3, Command(request, 14, buffer));
        Put(d, 4, Command(request, 2, buffer));  // CMD_READ: io_Error
        CorrectnessProbe.Report(241);            // host inserts disk B
        AwaitState(request, buffer, 0);
        Put(d, 5, Command(request, 13, buffer));
        Put(d, 6, Command(request, 14, buffer));
        Put(d, 7, Command(request, 2, buffer) == 512 ? 0u : 1u);
        Put(d, 8, APTR.ReadUInt32(buffer, 0));
        Exec.CloseDevice(request);
        CorrectnessProbe.Report(210);
        return 0;
    }
}
