using Amiga;
using CopperSFS;

namespace CopperSFS.Tests;

// Damaged or hostile classic SFS images (audit step 18): cyclic or
// out-of-range structures are reported as 213 after a bounded number of
// block reads, and never written through.
public sealed partial class AmigaSmartFileSystemTests
{
    // Record offsets in the Image() fixture.
    private const int HelloRecord = 56, NestedRecord = 24;
    private const int ReadBudget = 100;

    private static AmigaSmartFileSystemWriteCore.Work HostileWork() => new()
    {
        Meta = APTR.FromPointer(512), Data = APTR.FromPointer(1024),
        Bitmap = APTR.FromPointer(1536), Journal = APTR.FromPointer(2048)
    };

    private static int ReadsDuring(ref Disk disk, Func<Disk, Disk> action)
    {
        var before = disk.DurableReads;
        disk = action(disk);
        return disk.DurableReads - before;
    }

    [Fact]
    public void ExamineAllListsEachContainerFirstToLast()
    {
        var disk = new Disk(Image());
        uint cursor = 1; var nodes = new List<uint>();
        DOS.Error error;
        while ((error = AmigaSmartFileSystemCore.ExamineAllNext(ref disk, 1, ref cursor, APTR.FromPointer(512))) == DOS.Error.None) nodes.Add(cursor);
        Assert.Equal(DOS.Error.NoMoreEntries, error);
        // Docs then Hello: the reverse of ExNext's last-first order.
        Assert.Equal(new uint[] { 2, 3 }, nodes);
        cursor = 99; // a vanished entry lists from the start
        Assert.Equal(DOS.Error.None, AmigaSmartFileSystemCore.ExamineAllNext(ref disk, 1, ref cursor, APTR.FromPointer(512)));
        Assert.Equal(2u, cursor);
    }

    [Fact]
    public void SelfReferencingNodeIndexFailsWithinBoundedReads()
    {
        var image = Image();
        // Turn the node index leaf into a branch whose children are itself.
        var nodes = Block(image, 6);
        U32(nodes, 16, 2); U32(nodes, 20, 6u << 4); U32(nodes, 24, 6u << 4); Sum(nodes);
        var disk = new Disk(image);
        var result = 0; var error = DOS.Error.None;
        var reads = ReadsDuring(ref disk, d =>
        {
            result = AmigaSmartFileSystemCore.Read(ref d, 3, 0, APTR.FromPointer(4000), 16,
                APTR.FromPointer(512), APTR.FromPointer(1024), out error);
            return d;
        });
        Assert.Equal(-1, result);
        Assert.Equal(DOS.Error.DiskNotValidated, error);
        Assert.InRange(reads, 1, ReadBudget);
    }

    [Fact]
    public void ExtentCycleFailsWithinBoundedReads()
    {
        var image = Image();
        // Hello: 100 blocks long, but its extents 20 -> 23 -> 20 form a loop.
        var contents = Block(image, 7); U32(contents, HelloRecord + 16, 100 * Bytes); Sum(contents);
        var tree = Block(image, 5); U32(tree, 34, 20); Sum(tree);
        var disk = new Disk(image);
        var error = DOS.Error.None;
        var reads = ReadsDuring(ref disk, d =>
        {
            AmigaSmartFileSystemCore.Read(ref d, 3, 0, APTR.FromPointer(4000), 100 * Bytes,
                APTR.FromPointer(512), APTR.FromPointer(1024), out error);
            return d;
        });
        Assert.Equal(DOS.Error.DiskNotValidated, error);
        Assert.InRange(reads, 1, ReadBudget);
    }

    [Fact]
    public void TwoContainerDirectoryCycleFailsWithinBoundedReads()
    {
        var image = Image();
        // The root directory's containers 7 and 8 point at each other.
        var first = Block(image, 7); U32(first, 16, 8); Sum(first);
        var second = Block(image, 8); U32(second, 12, 1); U32(second, 16, 7); U32(second, 20, 7); Sum(second);
        var disk = new Disk(image);
        var error = DOS.Error.None;
        var reads = ReadsDuring(ref disk, d =>
        {
            AmigaSmartFileSystemCore.Resolve(ref d, 1, d.Name("Missing"), 7, APTR.FromPointer(512), out error);
            return d;
        });
        Assert.Equal(DOS.Error.DiskNotValidated, error);
        Assert.InRange(reads, 1, ReadBudget);
        // Listing the directory ends with 213 instead of cycling.
        var fib = APTR.FromPointer(2000);
        disk.Ram.AsSpan(2000, 260).Clear(); disk.WriteUInt32(fib, 0, 1);
        var listed = DOS.Error.None;
        for (var call = 0; call < 10 && listed == DOS.Error.None; call++)
        {
            reads = ReadsDuring(ref disk, d =>
            {
                listed = AmigaSmartFileSystemCore.ExamineNext(ref d, 1, fib, APTR.FromPointer(512), APTR.FromPointer(1024));
                return d;
            });
            Assert.InRange(reads, 0, ReadBudget);
        }
        Assert.Equal(DOS.Error.DiskNotValidated, listed);
    }

    [Theory]
    [InlineData(4u)]   // the transaction marker
    [InlineData(11u)]  // the redo record's own block
    public void OriginalTrstTargetingTheJournalFailsBeforeAnyWrite(uint target)
    {
        var image = Image();
        var log = Block(image, 11);
        Header(image, 11, 0x54525354); // TRST
        U16(log, 16, 7); U32(log, 18, target); log[22] = 0;
        log[23] = 0xC0; log[24] = (byte)'B'; log[25] = (byte)'A'; log[26] = (byte)'D'; log[27] = (byte)'!';
        log[28] = 0x7F; log[29] = 0x7E;
        Sum(log);
        var marker = Block(image, 4);
        U32(marker, 0, 0x54524641); U32(marker, 12, 11); Sum(marker);
        var disk = new Disk(image);
        var original = disk.Snapshot();
        var work = HostileWork();
        Assert.False(AmigaSmartFileSystemWriteCore.Recover(ref disk, ref work));
        Assert.Equal(DOS.Error.DiskNotValidated, work.Error);
        Assert.Equal(original, disk.Snapshot());
    }

    [Theory]
    [InlineData(0xFFFFFF00u, 1)]   // a key near the top of the 32-bit range
    [InlineData(126u, 2)]          // runs into the trailing root block
    public void ExtentOutsideTheVolumeFailsReadAndWriteWithoutWriting(uint key, int count)
    {
        var image = Image();
        // Nested's only extent is the tree's last record: move it.
        var tree = Block(image, 5); U32(tree, 44, key); U16(tree, 56, (ushort)count); Sum(tree);
        var sub = Block(image, 8); U32(sub, NestedRecord + 12, key); U32(sub, NestedRecord + 16, (uint)(count * Bytes)); Sum(sub);
        var disk = new Disk(image);
        var original = disk.Snapshot();
        Assert.Equal(-1, AmigaSmartFileSystemCore.Read(ref disk, 4, 0, APTR.FromPointer(4000), 16,
            APTR.FromPointer(512), APTR.FromPointer(1024), out var error));
        Assert.Equal(DOS.Error.DiskNotValidated, error);
        Assert.DoesNotContain(disk.DataReads, read => read.Block >= Blocks - 1);
        var work = HostileWork();
        disk.Ram[4000] = 0x77;
        var request = new AmigaSmartFileSystemWriteCore.Request { Node = 4, Buffer = APTR.FromPointer(4000), Length = 1 };
        Assert.False(AmigaSmartFileSystemWriteCore.Write(ref disk, ref work, ref request, out _));
        Assert.Equal(DOS.Error.DiskNotValidated, work.Error);
        Assert.Equal(original, disk.Snapshot());
    }
}
