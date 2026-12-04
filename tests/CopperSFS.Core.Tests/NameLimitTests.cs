using Amiga;

namespace CopperSFS.Tests;

public sealed partial class AmigaSmartFileSystemTests
{
    // SmartFilesystem 1.279 stores names of up to 107 characters and keeps
    // the first 107 of a longer one, for both creation and lookup.
    [Fact]
    public void NamesUpTo107CharactersAreStoredAndLongerOnesTruncated()
    {
        var disk = new Disk(Image());
        var name107 = new string('n', 106) + "x"; var name108 = name107 + "y";
        var work = BatchWork(ref disk);
        var file = new AmigaSmartFileSystemWriteCore.Request { Directory = 1, Name = disk.Name(name107), Length = 107 };
        Assert.True(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref file, false), work.Error.ToString());
        var meta = APTR.FromPointer(512);
        Assert.Equal(file.Node, AmigaSmartFileSystemCore.Resolve(ref disk, 1, disk.Name(name107), 107, meta, out _));
        // A 108-character name finds the same object, and cannot create a second one.
        Assert.Equal(file.Node, AmigaSmartFileSystemCore.Resolve(ref disk, 1, disk.Name(name108), 108, meta, out _));
        Assert.Equal(file.Node, AmigaSmartFileSystemReadOnlyCore.Resolve(ref disk, 1, disk.Name(name108), 108, meta, out _));
        work = BatchWork(ref disk);
        var again = new AmigaSmartFileSystemWriteCore.Request { Directory = 1, Name = disk.Name(name108), Length = 108 };
        Assert.False(AmigaSmartFileSystemWriteCore.Create(ref disk, ref work, ref again, false));
        Assert.Equal(DOS.Error.ObjectExists, work.Error);
        work = BatchWork(ref disk);
        var renamed = new AmigaSmartFileSystemWriteCore.Request { Node = file.Node, Directory = 1, Name = disk.Name("R" + name107), Length = 108 };
        Assert.True(AmigaSmartFileSystemWriteCore.Rename(ref disk, ref work, ref renamed), work.Error.ToString());
        Assert.Equal(file.Node, AmigaSmartFileSystemCore.Resolve(ref disk, 1, disk.Name(("R" + name107)[..107]), 107, meta, out _));
        work = BatchWork(ref disk);
        Assert.True(AmigaSmartFileSystemWriteCore.Remove(ref disk, ref work, file.Node), work.Error.ToString());
    }

    [Fact]
    public void FormatRefusesBlocksLargerThan32KiB()
    {
        Assert.True(AmigaVolumeGeometry.Create(4096, 32768, 1, out var fits));
        Assert.True(AmigaSmartFileSystemFormatCore.CanFormat(fits, 0x53465300));
        Assert.True(AmigaVolumeGeometry.Create(4096, 65536, 1, out var large));
        Assert.False(AmigaSmartFileSystemFormatCore.CanFormat(large, 0x53465300));
        Assert.False(AmigaSmartFileSystemFormatCore.CanFormat(large, 0x53465302));
    }
}
