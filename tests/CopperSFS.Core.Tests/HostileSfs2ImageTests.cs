using Amiga;
using CopperSFS;

namespace CopperSFS.Tests;

// Damaged or hostile images (audit step 18), on the read-only core used for
// SFS\2 and on both cores under a fixed-seed mutation fuzz.
public sealed partial class Sfs2ReadOnlyTests
{
    private const int ReadBudget = 100;
    private delegate void DiskOperation(ref Disk disk);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExamineAllListsEachContainerFirstToLastSkippingHidden(bool sfs2)
    {
        var disk = new Disk(Image(sfs2));
        uint cursor = 1; var nodes = new List<uint>();
        DOS.Error error;
        while ((error = AmigaSmartFileSystemReadOnlyCore.ExamineAllNext(ref disk, 1, ref cursor, Meta)) == DOS.Error.None) nodes.Add(cursor);
        Assert.Equal(DOS.Error.NoMoreEntries, error);
        Assert.Equal(new uint[] { 7, 9 }, nodes); // .recycled (2) is hidden
        Assert.Equal(0, disk.Writes);
    }

    [Theory]
    [InlineData("node-self")]
    [InlineData("extent-cycle")]
    [InlineData("container-cycle")]
    public void Sfs2CyclesFailWithinBoundedReads(string corruption)
    {
        var image = Image();
        switch (corruption)
        {
            case "node-self":
                // The node index becomes a branch whose children are itself.
                U32(image[7], 16, 2); U32(image[7], 20, 7u << 1); U32(image[7], 24, 7u << 1); U32(image[7], 28, 7u << 1);
                Seal(image[7], true); break;
            case "extent-cycle":
                // Payload is 20 blocks long; its extents 40 -> 50 -> 40 loop.
                U32(image[10], 24 + 16, (20u * 512) >> 16); U16(image[10], 24 + 20, (ushort)(20 * 512)); Seal(image[10], true);
                U32(image[6], 20, 50); U32(image[6], 16 + 16 + 4, 40); U32(image[6], 16 + 16 + 8, 40); Seal(image[6], true); break;
            case "container-cycle":
                // The root directory's containers 8 and 10 point at each other,
                // with back-pointers that agree.
                U32(image[8], 16, 10);
                U32(image[10], 12, 1); U32(image[10], 16, 8); U32(image[10], 20, 8);
                Seal(image[8], true); Seal(image[10], true); break;
        }
        var disk = new Disk(image);
        var error = DOS.Error.None;
        if (corruption == "container-cycle")
            AmigaSmartFileSystemReadOnlyCore.Resolve(ref disk, 1, disk.Name("Missing"), 7, Meta, out error);
        else
            AmigaSmartFileSystemReadOnlyCore.Read(ref disk, 8, 0, Target, 20 * 512 > 8192 ? 8192u : 20 * 512, Meta, Data, out error);
        Assert.Equal(DOS.Error.DiskNotValidated, error);
        Assert.InRange(disk.Reads, 1, ReadBudget);
        Assert.Equal(0, disk.Writes); Assert.Equal(0, disk.Flushes);
    }

    // Random byte damage to metadata blocks, half the time with a valid
    // checksum so the damage reaches the parsers. Every read entry point must
    // return (no exception), stay within a small read budget and never write.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MutatedImagesNeverThrowLoopOrWriteOnReadPaths(bool sfs2)
    {
        var random = new Random(sfs2 ? 0x5F52 : 0x5F50);
        var metadata = Image(sfs2).Where(pair => pair.Key < 40 || pair.Key > 42).Select(pair => pair.Key).ToArray();
        const int perOperation = 1000;
        for (var iteration = 0; iteration < 3000; iteration++)
        {
            var image = Image(sfs2);
            for (int changes = random.Next(1, 5), i = 0; i < changes; i++)
            {
                var block = image[metadata[random.Next(metadata.Length)]];
                var at = random.Next(12, 512);
                block[at] = random.Next(4) switch { 0 => 0, 1 => 0xFF, 2 => (byte)(block[at] ^ (1 << random.Next(8))), _ => (byte)random.Next(256) };
            }
            if (random.Next(2) == 0) foreach (var block in image.Values.Take(9)) Seal(block, sfs2);
            var disk = new Disk(image);
            var context = $"{(sfs2 ? "SFS2" : "SFS0")} iteration {iteration}";
            void Bounded(string operation, DiskOperation body)
            {
                disk.Reads = 0;
                body(ref disk);
                Assert.True(disk.Reads <= perOperation, $"{context}: {operation} read {disk.Reads} blocks");
            }
            Bounded("mount", (ref Disk d) => AmigaSmartFileSystemReadOnlyCore.Mount(ref d, Meta, out _));
            Bounded("resolve", (ref Disk d) => AmigaSmartFileSystemReadOnlyCore.Resolve(ref d, 1, d.Name("SFS:docs/pAyLoAd"), 16, Meta, out _));
            Bounded("describe", (ref Disk d) => AmigaSmartFileSystemReadOnlyCore.Describe(ref d, 8, Meta, out _));
            Bounded("read", (ref Disk d) => AmigaSmartFileSystemReadOnlyCore.Read(ref d, 8, 0, Target, 2000, Meta, Data, out _));
            Bounded("list", (ref Disk d) =>
            {
                uint cursor = 1;
                for (var entries = 0; entries < 64 &&
                    AmigaSmartFileSystemReadOnlyCore.ExamineNext(ref d, 1, ref cursor, Meta, out _) == DOS.Error.None; entries++) { }
            });
            Bounded("count", (ref Disk d) => AmigaSmartFileSystemReadOnlyCore.CountUsed(ref d, Meta, out _));
            if (!sfs2)
            {
                Bounded("classic mount", (ref Disk d) => AmigaSmartFileSystemCore.Mount(ref d, Meta));
                Bounded("classic resolve", (ref Disk d) => AmigaSmartFileSystemCore.Resolve(ref d, 1, d.Name("docs/payload"), 12, Meta, out _));
                Bounded("classic read", (ref Disk d) => AmigaSmartFileSystemCore.Read(ref d, 8, 0, Target, 2000, Meta, Data, out _));
                Bounded("classic list", (ref Disk d) =>
                {
                    var fib = APTR.FromPointer(6000); d.Clear(fib, 260); d.WriteUInt32(fib, 0, 1);
                    for (var entries = 0; entries < 64 &&
                        AmigaSmartFileSystemCore.ExamineNext(ref d, 1, fib, Meta, Data) == DOS.Error.None; entries++) { }
                });
            }
            Assert.True(disk.Writes == 0 && disk.Flushes == 0, $"{context}: a read path wrote");
            // Recovery may try to write (this disk refuses); it must still return.
            if (sfs2)
            {
                var w2 = new AmigaSmartFileSystem2WriteCore.Work
                { Meta = Meta, Data = Data, Bitmap = APTR.FromPointer(1536), Journal = APTR.FromPointer(2048) };
                Bounded("recover", (ref Disk d) => AmigaSmartFileSystem2WriteCore.Recover(ref d, ref w2));
            }
            else
            {
                var w = new AmigaSmartFileSystemWriteCore.Work
                { Meta = Meta, Data = Data, Bitmap = APTR.FromPointer(1536), Journal = APTR.FromPointer(2048) };
                Bounded("recover", (ref Disk d) => AmigaSmartFileSystemWriteCore.Recover(ref d, ref w));
            }
        }
    }
}
