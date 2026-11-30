using Amiga;

namespace CopperSFS.Tests;

public sealed partial class AmigaSmartFileSystemTests
{
    // Delete ALL / MatchNext: list an entry, delete it, list the next. Every
    // entry must be visited once and the scan must end with NoMoreEntries.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ExamineNextContinuesAfterTheListedEntryIsDeleted(bool cursor, bool clearHint)
    {
        var disk = new Disk(Image()); var work = BatchWork(ref disk);
        var drawer = new AmigaSmartFileSystemWriteCore.Request { Directory = 1, Name = disk.Name("D"), Length = 1 };
        Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref drawer, true), work.Error.ToString());
        var created = new HashSet<uint>();
        for (var i = 0; i < 60; i++)
        {
            work = BatchWork(ref disk);
            var file = new AmigaSmartFileSystemWriteCore.Request { Directory = drawer.Node, Name = disk.Name($"File{i:D2}"), Length = 6 };
            Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref file, false), work.Error.ToString());
            created.Add(file.Node);
        }
        var fib = APTR.FromPointer(100000); var meta = APTR.FromPointer(512); var data = APTR.FromPointer(1024);
        var entries = APTR.FromPointer(110000);
        Assert.True(AmigaSmartFileSystemCore.Examine(ref disk, drawer.Node, fib, meta));
        var state = new AmigaSmartFileSystemCore.DirectoryCursor { Entries = entries, Capacity = 32 };
        var visited = new List<uint>();
        DOS.Error error;
        while (true)
        {
            // Mutations invalidate the handler's per-lock cursor.
            state.Wanted = 0;
            error = cursor ? AmigaSmartFileSystemCore.ExamineNext(ref disk, ref state, drawer.Node, fib, meta, data)
                : AmigaSmartFileSystemCore.ExamineNext(ref disk, drawer.Node, fib, meta, data);
            if (error != DOS.Error.None) break;
            var node = disk.ReadUInt32(fib, 0); visited.Add(node);
            if (clearHint) disk.Clear(APTR.FromPointer(fib.Raw + 248), 12);
            work = BatchWork(ref disk);
            Assert.True(AmigaSmartFileSystemWriteCore.Remove(ref disk, ref work, node), work.Error.ToString());
        }
        Assert.Equal(DOS.Error.NoMoreEntries, error);
        Assert.Equal(created.Order(), visited.Order());
        Assert.True(AmigaSmartFileSystemCore.Examine(ref disk, drawer.Node, fib, meta));
        Assert.Equal(DOS.Error.NoMoreEntries, AmigaSmartFileSystemCore.ExamineNext(ref disk, drawer.Node, fib, meta, data));
    }

    // Deleting only some entries while listing visits each survivor once.
    [Fact]
    public void ExamineNextVisitsSurvivorsOnceWhenEveryOtherEntryIsDeleted()
    {
        var disk = new Disk(Image()); var work = BatchWork(ref disk);
        var drawer = new AmigaSmartFileSystemWriteCore.Request { Directory = 1, Name = disk.Name("D"), Length = 1 };
        Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref drawer, true));
        for (var i = 0; i < 40; i++)
        {
            work = BatchWork(ref disk);
            var file = new AmigaSmartFileSystemWriteCore.Request { Directory = drawer.Node, Name = disk.Name($"File{i:D2}"), Length = 6 };
            Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref file, false));
        }
        var fib = APTR.FromPointer(100000); var meta = APTR.FromPointer(512); var data = APTR.FromPointer(1024);
        Assert.True(AmigaSmartFileSystemCore.Examine(ref disk, drawer.Node, fib, meta));
        var visited = new List<uint>(); var index = 0;
        while (AmigaSmartFileSystemCore.ExamineNext(ref disk, drawer.Node, fib, meta, data) == DOS.Error.None)
        {
            var node = disk.ReadUInt32(fib, 0); visited.Add(node);
            if (index++ % 2 == 0) { work = BatchWork(ref disk); Assert.True(AmigaSmartFileSystemWriteCore.Remove(ref disk, ref work, node)); }
        }
        Assert.Equal(40, visited.Count); Assert.Equal(40, visited.Distinct().Count());
    }
}
