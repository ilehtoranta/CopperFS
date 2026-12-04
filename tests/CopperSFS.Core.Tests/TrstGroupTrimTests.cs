using Amiga;

namespace CopperSFS.Tests;

public sealed partial class AmigaSmartFileSystemTests
{
    // A pending TRST group frees blocks that the durable checkpoint still
    // references. Manual TRIM must refuse while it is attached; otherwise a
    // power cut before the group commits leaves the durable file pointing at
    // discarded sectors.
    [Theory]
    [InlineData(0u)]
    [InlineData(17u)]
    public void ManualTrimRefusesWhileTrstGroupIsPendingAndSucceedsAfterCommit(uint position)
    {
        var seed = GroupSeed(4096);
        var update = Enumerable.Range(0, 2048).Select(i => (byte)(i * 29 + 5)).ToArray();
        var final = seed.Bytes.ToArray(); update.CopyTo(final, (int)position);
        var disk = new Disk(seed.Image.ToArray()) { Buffered = true };
        Assert.True(AmigaSmartFileSystemWriteCore.InitializeTrstGroup(ref disk, GroupAddress, 192 * 1024));
        Assert.True(GroupWrite(ref disk, seed.Node, position, update));
        Assert.True(disk.RedoOverlay.IsNotNull);

        var work = TrstWork();
        Assert.False(AmigaSmartFileSystemWriteCore.Trim(ref disk, ref work, APTR.Null, 0, out _));
        Assert.Equal(DOS.Error.DiskNotValidated, work.Error);
        Assert.Empty(disk.DiscardRequests);
        // Nothing was discarded: a cut now still recovers the old contents.
        var cut = new Disk(disk.Snapshot()); var recoverWork = TrstWork();
        Assert.True(AmigaSmartFileSystemWriteCore.Recover(ref cut, ref recoverWork));
        Assert.Equal(seed.Bytes, GroupRead(ref cut, seed.Node));

        work = TrstWork();
        Assert.True(AmigaSmartFileSystemWriteCore.FlushTrstGroup(ref disk, ref work, GroupAddress));
        work = TrstWork();
        Assert.True(AmigaSmartFileSystemWriteCore.Trim(ref disk, ref work, APTR.Null, 0, out _), work.Error.ToString());
        Assert.NotEmpty(disk.DiscardRequests);
        Assert.Equal(final, GroupRead(ref disk, seed.Node));
        var remounted = new Disk(disk.Snapshot());
        Assert.Equal(final, GroupRead(ref remounted, seed.Node));
    }
}
