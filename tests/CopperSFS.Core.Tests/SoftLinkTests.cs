using System.Text;
using Amiga;

namespace CopperSFS.Tests;

public sealed partial class AmigaSmartFileSystemTests
{
    // SmartFilesystem 1.279 soft links: an object with bits 64 whose data
    // field names an SLNK admin block holding the target text.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SoftLinksAreCreatedReadAndDeleted(bool trst)
    {
        var disk = new Disk(Image());
        AmigaSmartFileSystemWriteCore.Work Work() => trst ? TrstWork() : BatchWork(ref disk);
        var target = APTR.FromPointer(60000); var output = APTR.FromPointer(61000); var path = APTR.FromPointer(62000);
        Encoding.ASCII.GetBytes("Dir/A\0").CopyTo(disk.Ram, 60000);
        var work = Work();
        var link = new AmigaSmartFileSystemWriteCore.Request { Directory = 1, Name = disk.Name("SL"), Length = 2, LinkTarget = target, LinkLength = 5 };
        Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref link, false), work.Error.ToString());

        var fib = APTR.FromPointer(100000); var meta = APTR.FromPointer(512); var data = APTR.FromPointer(1024);
        Assert.True(AmigaSmartFileSystemCore.Examine(ref disk, link.Node, fib, meta));
        Assert.Equal(3u, disk.ReadUInt32(fib, 4));
        Assert.Equal(0u, disk.ReadUInt32(fib, 124));

        // A link used as a path component reports ERROR_IS_SOFT_LINK.
        Encoding.ASCII.GetBytes("SL/x\0").CopyTo(disk.Ram, 62000);
        Assert.Equal(0u, AmigaSmartFileSystemCore.Resolve(ref disk, 1, path, 4, meta, out var error));
        Assert.Equal(DOS.Error.IsSoftLink, error);
        // ACTION_READ_LINK returns the target followed by the rest of the path.
        Assert.Equal(7, AmigaSmartFileSystemReadOnlyCore.ReadLink(ref disk, 1, path, output, 64, meta, data, out error));
        Assert.Equal("Dir/A/x", Encoding.ASCII.GetString(disk.Ram, 61000, 7));
        Assert.Equal(0, disk.Ram[61007]);
        Assert.Equal(-2, AmigaSmartFileSystemReadOnlyCore.ReadLink(ref disk, 1, path, output, 7, meta, data, out error));
        Assert.Equal(DOS.Error.LineTooLong, error);
        Encoding.ASCII.GetBytes(":SL\0").CopyTo(disk.Ram, 62000);
        var colon = AmigaSmartFileSystemReadOnlyCore.ReadLink(ref disk, 1, path, output, 64, meta, data, out error);
        Assert.True(colon == 6, $"{colon} {error}"); // the volume prefix is kept
        Assert.Equal(":Dir/A", Encoding.ASCII.GetString(disk.Ram, 61000, 6));

        var remounted = new Disk(disk.Snapshot()); Encoding.ASCII.GetBytes(":SL\0").CopyTo(remounted.Ram, 62000);
        Assert.Equal(6, AmigaSmartFileSystemReadOnlyCore.ReadLink(ref remounted, 1, path, output, 64, meta, data, out _));

        work = Work();
        Assert.True(AmigaSmartFileSystemWriteCore.Remove(ref disk, ref work, link.Node), work.Error.ToString());
        Assert.Equal(0u, AmigaSmartFileSystemCore.Resolve(ref disk, 1, disk.Name("SL"), 2, meta, out error));
        Assert.Equal(DOS.Error.ObjectNotFound, error);
        // The SLNK block went back to the admin space: a second link reuses it.
        work = Work();
        var again = new AmigaSmartFileSystemWriteCore.Request { Directory = 1, Name = disk.Name("SM"), Length = 2, LinkTarget = target, LinkLength = 5 };
        Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref again, false), work.Error.ToString());
    }

    [Fact]
    public void SoftLinkTargetMustFitTheBlock()
    {
        var disk = new Disk(Image()); var work = BatchWork(ref disk);
        var link = new AmigaSmartFileSystemWriteCore.Request
        { Directory = 1, Name = disk.Name("SL"), Length = 2, LinkTarget = APTR.FromPointer(60000), LinkLength = Bytes - 24 };
        Assert.False(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref link, false));
        Assert.Equal(DOS.Error.LineTooLong, work.Error);
    }
}
