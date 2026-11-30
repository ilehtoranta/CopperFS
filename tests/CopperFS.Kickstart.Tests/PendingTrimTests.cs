using System.Buffers.Binary;
using Amiga;
using CopperDisk;

namespace CopperFS.Kickstart.Tests;

public sealed class PendingTrimTheoryAttribute : TheoryAttribute
{
    public PendingTrimTheoryAttribute()
    {
        if (!File.Exists(Environment.GetEnvironmentVariable("COPPERSHARP_KICKSTART31_ROM")) ||
            !File.Exists(Environment.GetEnvironmentVariable("COPPERFS_SFS_HANDLER")) ||
            !File.Exists(Environment.GetEnvironmentVariable("COPPERFS_SFS2_HANDLER")))
            Skip = "Supply a licensed Kickstart 3.1 ROM, COPPERFS_SFS_HANDLER and COPPERFS_SFS2_HANDLER.";
    }
}

public sealed partial class OriginalHandlerCorrectnessTests
{
    // Manual TRIM while an overwrite is still buffered (file open, group not
    // committed) must only discard blocks that are free on disk at the time of
    // the discard. Discarding a block the durable state still references would
    // corrupt the file if power failed before the group committed.
    [PendingTrimTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task ManualTrimNeverDiscardsDurablyReferencedBlocks(string media)
    {
        var handler = Environment.GetEnvironmentVariable(media == "sfs" ? "COPPERFS_SFS_HANDLER" : "COPPERFS_SFS2_HANDLER")!;
        var root = SfsReference.Root("pending-trim", media);
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var hook = new DurableDiscardHook();
        var image = await Run(root, media == "sfs" ? "sfs" : "sfs2", "candidate", handler, SfsReference.Media(media), true,
            "PendingTrimProbe::" + SfsReference.Stem(media), deviceHook: hook);
        var data = ProbeData(root, "candidate");
        output.WriteLine($"{media}: trim result {data[0]}, error {data[1]}, discards {hook.Discards}, blocks {hook.DiscardedBlocks}");
        Assert.Empty(hook.Violations);
        Assert.Equal(0u, data[2]); // The file read back intact after the trim.
        Assert.NotEqual(0u, data[0]); // The pending group was committed and the trim ran.
        Assert.True(hook.Discards > 0);
        Assert.NotNull(image);
    }

    private sealed class DurableDiscardHook : IAmigaHardfileDiscardIoHook
    {
        public int Discards; public long DiscardedBlocks;
        public readonly List<string> Violations = [];
        public bool SupportsDiscard => true;
        public uint MaximumDiscardSectors => 4096;
        public bool FlushOnDispose => false;
        public void ObserveOpen(int unit) { }
        public void ObserveCommand(ushort command) { }
        public void Read(FileStream file, long offset, Span<byte> bytes) { file.Position = offset; file.ReadExactly(bytes); }
        public void Write(FileStream file, long offset, ReadOnlySpan<byte> bytes) { file.Position = offset; file.Write(bytes); }
        public void Flush(FileStream file) => file.Flush(true);
        public void Discard(FileStream file, long offset, int bytes)
        {
            Discards++;
            // Check each discarded block against the bitmap currently on disk.
            Span<byte> block = stackalloc byte[512];
            file.Position = 0; file.ReadExactly(block);
            var bitmapBase = BinaryPrimitives.ReadUInt32BigEndian(block[96..]);
            for (var at = 0L; at < bytes; at += 512)
            {
                var number = (uint)((offset + at) / 512); DiscardedBlocks++;
                file.Position = (bitmapBase + number / 4000) * 512L; file.ReadExactly(block);
                var bit = number % 4000;
                if ((block[12 + (int)(bit / 8)] & (0x80 >> (int)(bit % 8))) == 0)
                    Violations.Add($"block {number} is allocated on disk");
            }
            var poison = new byte[bytes]; Array.Fill(poison, (byte)0xD7);
            file.Position = offset; file.Write(poison); file.Flush(true);
        }
    }
}

public static class PendingTrimProbe
{
    public static int Sfs() => Run(true);
    public static int Sfs2() => Run(false);

    private static int Run(bool classic)
    {
        var library = global::Amiga.Exec.OpenLibrary("dos.library", 37);
        if (!library.HasValue) { CorrectnessProbe.Report(250); return 10; }
        DOS.DOSLibraryBase = library.Value;
        APTR.WriteUInt32(global::Amiga.Exec.FindTask(CString.FromPointer(0)), 184, uint.MaxValue);
        var control = APTR.FromPointer(global::Amiga.Exec.AllocMem(1024,
            global::Amiga.Exec.MemoryFlags.Public | global::Amiga.Exec.MemoryFlags.Clear));
        var data = APTR.FromPointer(global::Amiga.Exec.AllocMem(65536,
            global::Amiga.Exec.MemoryFlags.Public | global::Amiga.Exec.MemoryFlags.Fast));
        if (control.IsNull || data.IsNull) { CorrectnessProbe.Report(250); return 11; }
        CorrectnessProbe.Report(200);
        for (var shift = 24; shift >= 0; shift -= 8) CorrectnessProbe.Report((int)(control.Raw >> shift));
        var mount = SequentialReadProbe.Mount(control, true, classic);
        if (mount != 0) return CorrectnessProbe.Failed(control, (uint)mount);
        var port = DOS.DeviceProc("SEQ0:");
        if (port.IsNull) return CorrectnessProbe.Failed(control, 20);
        // Overwrite the head of the payload and keep the handle open, so the
        // replacement stays in the accepted (uncommitted) group.
        var file = DOS.Open("SEQ0:Payload", DOS.FileMode.OldFile);
        if (!file.HasValue) return CorrectnessProbe.Failed(control, 21);
        for (var i = 0; i < 65536; i++) APTR.WriteUInt8(data, i, (byte)(i * 7 + 1));
        if (DOS.Write(file.Value, data, 65536) != 65536) return CorrectnessProbe.Failed(control, 22);
        var record = APTR.FromPointer(control.Raw + 512);
        APTR.WriteUInt32(record, 0, 32); APTR.WriteUInt32(record, 4, 1); APTR.WriteUInt32(record, 8, 0);
        var result = DOS.DoPkt(port, 0x43535452, unchecked((int)record.Raw), 0, 0, 0, 0);
        var error = DOS.IoErr();
        if (DOS.Close(file.Value) == 0) return CorrectnessProbe.Failed(control, 23);
        // Read the whole payload back: the overwritten head and original tail.
        uint mismatches = 0;
        file = DOS.Open("SEQ0:Payload", DOS.FileMode.OldFile);
        if (!file.HasValue) return CorrectnessProbe.Failed(control, 24);
        for (var at = 0; at < 1048576; at += 65536)
        {
            if (DOS.Read(file.Value, data, 65536) != 65536) return CorrectnessProbe.Failed(control, 25);
            for (var i = 0; i < 65536; i++)
            {
                var n = at + i;
                var expected = n < 65536 ? (byte)(n * 7 + 1) : (byte)(n * 17 + (n >> 9) * 31 + (n >> 17) * 7 + 3);
                if (APTR.ReadUInt8(data, i) != expected) mismatches++;
            }
        }
        DOS.Close(file.Value);
        var d = APTR.FromPointer(control.Raw + 512);
        APTR.WriteUInt32(d, 0, unchecked((uint)result)); APTR.WriteUInt32(d, 4, unchecked((uint)error));
        APTR.WriteUInt32(d, 8, mismatches);
        CorrectnessProbe.Report(210);
        return 0;
    }
}
