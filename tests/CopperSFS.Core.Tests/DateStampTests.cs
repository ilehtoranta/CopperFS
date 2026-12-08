using Amiga;

namespace CopperSFS.Tests;

public sealed partial class AmigaSmartFileSystemTests
{
    private static uint ObjectDate(ref Disk disk, uint node)
    {
        var fib = APTR.FromPointer(100000);
        Assert.True(AmigaSmartFileSystemCore.Examine(ref disk, node, fib, APTR.FromPointer(512)));
        return disk.ReadUInt32(fib, 132) * 86400 + disk.ReadUInt32(fib, 136) * 60 + disk.ReadUInt32(fib, 140) / 50;
    }

    // SmartFilesystem 1.279 dates new objects and the directory whose entries
    // change (create, delete, rename), but not on protection changes.
    [Fact]
    public void GroupedMutationsDateNewObjectsAndChangedDirectories()
    {
        var disk = new Disk(Image()) { Buffered = true, CheckReadOnlyViews = true, ReturnScratchMetadataViews = true, BorrowRedoImages = true };
        Assert.True(AmigaSmartFileSystemWriteCore.InitializeTrstGroup(ref disk, GroupAddress, 192 * 1024));
        bool Run(AmigaSmartFileSystemWriteCore.TrstOperation operation, ref AmigaSmartFileSystemWriteCore.Request request, uint now)
        {
            var work = TrstWork(); work.StampTime = true; work.Now = now;
            var ok = AmigaSmartFileSystemWriteCore.ExecuteTrstGroup(ref disk, ref work, ref request, operation, GroupAddress, out _);
            Assert.True(ok, work.Error.ToString());
            return ok;
        }
        var drawer = new AmigaSmartFileSystemWriteCore.Request { Directory = 1, Name = disk.Name("D"), Length = 1 };
        Run(AmigaSmartFileSystemWriteCore.TrstOperation.CreateDirectory, ref drawer, 1000);
        Assert.Equal(1000u, ObjectDate(ref disk, drawer.Node));
        Assert.Equal(1000u, ObjectDate(ref disk, 1));
        var file = new AmigaSmartFileSystemWriteCore.Request { Directory = drawer.Node, Name = disk.Name("F"), Length = 1 };
        Run(AmigaSmartFileSystemWriteCore.TrstOperation.CreateFile, ref file, 2000);
        Assert.Equal(2000u, ObjectDate(ref disk, drawer.Node));
        var remove = new AmigaSmartFileSystemWriteCore.Request { Node = file.Node };
        Run(AmigaSmartFileSystemWriteCore.TrstOperation.Remove, ref remove, 3000);
        Assert.Equal(3000u, ObjectDate(ref disk, drawer.Node));
        var flush = TrstWork();
        Assert.True(AmigaSmartFileSystemWriteCore.FlushTrstGroup(ref disk, ref flush, GroupAddress), flush.Error.ToString());
        var remounted = new Disk(disk.Snapshot());
        Assert.Equal(3000u, ObjectDate(ref remounted, drawer.Node));
        Assert.Equal(1000u, ObjectDate(ref remounted, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MutationsDateNewObjectsAndChangedDirectories(bool trst)
    {
        var disk = new Disk(Image());
        AmigaSmartFileSystemWriteCore.Work Work(uint now)
        {
            var work = trst ? TrstWork() : BatchWork(ref disk);
            work.StampTime = true; work.Now = now; return work;
        }
        var work = Work(1000);
        var drawer = new AmigaSmartFileSystemWriteCore.Request { Directory = 1, Name = disk.Name("D"), Length = 1 };
        Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref drawer, true), work.Error.ToString());
        Assert.Equal(1000u, ObjectDate(ref disk, drawer.Node));
        Assert.Equal(1000u, ObjectDate(ref disk, 1));

        work = Work(2000);
        var file = new AmigaSmartFileSystemWriteCore.Request { Directory = drawer.Node, Name = disk.Name("F"), Length = 1 };
        Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref file, false), work.Error.ToString());
        Assert.Equal(2000u, ObjectDate(ref disk, file.Node));
        Assert.Equal(2000u, ObjectDate(ref disk, drawer.Node));
        Assert.Equal(1000u, ObjectDate(ref disk, 1));

        work = Work(3000);
        var rename = new AmigaSmartFileSystemWriteCore.Request { Node = file.Node, Directory = drawer.Node, Name = disk.Name("G"), Length = 1 };
        Assert.True(AmigaSmartFileSystemWriteCore.Rename(ref disk, ref work, ref rename), work.Error.ToString());
        Assert.Equal(2000u, ObjectDate(ref disk, file.Node));
        Assert.Equal(3000u, ObjectDate(ref disk, drawer.Node));

        work = Work(4000);
        Assert.True(AmigaSmartFileSystemWriteCore.Remove(ref disk, ref work, file.Node), work.Error.ToString());
        Assert.Equal(4000u, ObjectDate(ref disk, drawer.Node));
        Assert.Equal(1000u, ObjectDate(ref disk, 1));
        var remounted = new Disk(disk.Snapshot());
        Assert.Equal(4000u, ObjectDate(ref remounted, drawer.Node));
    }
}
