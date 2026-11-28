using System.Buffers.Binary;

namespace CopperIso9660.Tests;

public sealed class Iso9660Tests
{
    private const int Bytes = Iso9660.SectorBytes;
    private const uint Scratch = 4;
    private const uint Name = Scratch + Bytes;
    private const uint Output = Name + 64;

    [Fact]
    public void AcceptsAnUnsetDirectorySequenceOnSingleVolumeMedia()
    {
        var disc = CreateDisc();
        Both16(disc[17].AsSpan(156 + 28), 0);
        Both16(disc[20].AsSpan(28), 0);
        var io = new Platform(disc);
        Assert.Equal(IsoResult.Ok, Iso9660.Mount(ref io, (uint)disc.Length, Scratch, out var volume));
        Assert.Equal(IsoResult.Ok, Find(ref io, in volume, in volume.Root, "BOOT"u8, out _));
        Both16(disc[20].AsSpan(28), 2);
        Assert.Equal(IsoResult.Unsupported, Find(ref io, in volume, in volume.Root, "BOOT"u8, out _));
    }

    [Fact]
    public void MountsAndReadsStartupFileAcrossSectors()
    {
        var disc = CreateDisc();
        var io = new Platform(disc);
        Assert.Equal(IsoResult.Ok, Iso9660.Mount(ref io, (uint)disc.Length, Scratch, out var volume));
        Assert.Equal(19u, volume.Root.Sector);
        Assert.Equal(IsoResult.Ok, Find(ref io, in volume, in volume.Root, "s"u8, out var scripts));
        Assert.Equal(IsoResult.Ok, Find(ref io, in volume, in scripts, "Startup-Sequence"u8, out var script));
        Assert.Equal(IsoResult.Ok, Find(ref io, in volume, in scripts, "startup-sequence.;1"u8, out _));
        Assert.Equal(IsoResult.NotFound, Find(ref io, in volume, in scripts, "startup"u8, out _));

        Assert.Equal(IsoResult.Ok, Iso9660.Read(ref io, in volume, in script, Bytes - 2, Output, 32,
            Scratch, out var actual));
        Assert.Equal(5u, actual);
        Assert.Equal("hello"u8.ToArray(), io.Memory.AsSpan((int)Output, 5).ToArray());
        Assert.Equal(IsoResult.Ok, Iso9660.Read(ref io, in volume, in script, Bytes + 3, Output, 32,
            Scratch, out actual));
        Assert.Equal(0u, actual);
    }

    [Fact]
    public void DirectoryEnumerationSkipsPaddingToFindTheNextSector()
    {
        var disc = CreateDisc();
        var io = new Platform(disc);
        Assert.Equal(IsoResult.Ok, Iso9660.Mount(ref io, (uint)disc.Length, Scratch, out var volume));
        uint cursor = 0;
        Assert.Equal(IsoResult.Ok, Iso9660.Next(ref io, in volume, in volume.Root, Scratch, ref cursor,
            out var child, out var name, out var length));
        Assert.True(child.IsDirectory);
        Assert.Equal("S"u8.ToArray(), io.Memory.AsSpan((int)name, (int)length).ToArray());
        Assert.Equal(IsoResult.Ok, Iso9660.Next(ref io, in volume, in volume.Root, Scratch, ref cursor,
            out child, out name, out length));
        Assert.False(child.IsDirectory);
        Assert.Equal("BOOT;1"u8.ToArray(), io.Memory.AsSpan((int)name, (int)length).ToArray());
        Assert.Equal(IsoResult.End, Iso9660.Next(ref io, in volume, in volume.Root, Scratch, ref cursor,
            out _, out _, out _));
    }

    [Fact]
    public void RejectsMismatchedGeometryAndOutOfBoundsExtents()
    {
        var disc = CreateDisc();
        var io = new Platform(disc);
        disc[17][84] = 1;
        Assert.Equal(IsoResult.InvalidDisc, Iso9660.Mount(ref io, (uint)disc.Length, Scratch, out _));
        disc[17][84] = 0;
        Assert.Equal(IsoResult.Ok, Iso9660.Mount(ref io, (uint)disc.Length, Scratch, out var volume));
        Record(disc[20], "BOOT;1"u8, 23, Bytes + 1, 0);
        Assert.Equal(IsoResult.InvalidDisc, Find(ref io, in volume, in volume.Root, "BOOT"u8, out _));
    }

    [Fact]
    public void FileReadReportsThePrefixWhenTheNextSectorFails()
    {
        var disc = CreateDisc();
        var io = new Platform(disc);
        Assert.Equal(IsoResult.Ok, Iso9660.Mount(ref io, (uint)disc.Length, Scratch, out var volume));
        Assert.Equal(IsoResult.Ok, Find(ref io, in volume, in volume.Root, "S"u8, out var scripts));
        Assert.Equal(IsoResult.Ok, Find(ref io, in volume, in scripts, "STARTUP-SEQUENCE"u8, out var script));
        io.FailedSector = 23;
        Assert.Equal(IsoResult.IoError, Iso9660.Read(ref io, in volume, in script, Bytes - 2, Output, 5,
            Scratch, out var actual));
        Assert.Equal(2u, actual);
        Assert.Equal("he"u8.ToArray(), io.Memory.AsSpan((int)Output, 2).ToArray());
    }

    private static IsoResult Find(ref Platform io, in IsoVolume volume, in IsoExtent directory,
        ReadOnlySpan<byte> name, out IsoExtent result)
    {
        name.CopyTo(io.Memory.AsSpan((int)Name));
        return Iso9660.Find(ref io, in volume, in directory, Scratch, Name, (uint)name.Length, out result);
    }

    private static byte[][] CreateDisc()
    {
        var disc = new byte[24][];
        for (var index = 0; index < disc.Length; index++) disc[index] = new byte[Bytes];
        Descriptor(disc[16], 0);
        var primary = disc[17];
        Descriptor(primary, 1);
        Both32(primary.AsSpan(80), (uint)disc.Length);
        Both16(primary.AsSpan(120), 1);
        Both16(primary.AsSpan(124), 1);
        Both16(primary.AsSpan(128), Bytes);
        Record(primary.AsSpan(156), [0], 19, 2 * Bytes, 2);
        Descriptor(disc[18], 255);
        var root = disc[19].AsSpan();
        root = root[Record(root, [0], 19, 2 * Bytes, 2)..];
        root = root[Record(root, [1], 19, 2 * Bytes, 2)..];
        Record(root, "S"u8, 21, Bytes, 2);
        Record(disc[20], "BOOT;1"u8, 22, 1, 0);
        var scripts = disc[21].AsSpan();
        scripts = scripts[Record(scripts, [0], 21, Bytes, 2)..];
        scripts = scripts[Record(scripts, [1], 19, 2 * Bytes, 2)..];
        Record(scripts, "STARTUP-SEQUENCE.;1"u8, 22, Bytes + 3, 0);
        "he"u8.CopyTo(disc[22].AsSpan(Bytes - 2));
        "llo"u8.CopyTo(disc[23]);
        return disc;
    }

    private static void Descriptor(Span<byte> buffer, byte kind)
    {
        buffer[0] = kind;
        "CD001"u8.CopyTo(buffer[1..]);
        buffer[6] = 1;
    }

    private static int Record(Span<byte> buffer, ReadOnlySpan<byte> name, uint sector, uint bytes, byte flags)
    {
        int length = 33 + name.Length + (1 - (name.Length & 1));
        buffer[..length].Clear();
        buffer[0] = (byte)length;
        Both32(buffer[2..], sector);
        Both32(buffer[10..], bytes);
        buffer[25] = flags;
        Both16(buffer[28..], 1);
        buffer[32] = (byte)name.Length;
        name.CopyTo(buffer[33..]);
        return length;
    }

    private static void Both16(Span<byte> buffer, ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[2..], value);
    }

    private static void Both32(Span<byte> buffer, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
        BinaryPrimitives.WriteUInt32BigEndian(buffer[4..], value);
    }

    private struct Platform(byte[][] disc) : IIso9660Platform
    {
        public readonly byte[] Memory = new byte[Bytes + 200];
        public uint FailedSector = uint.MaxValue;
        public bool ReadSector(uint sector, uint destination)
        {
            if (sector == FailedSector || sector >= disc.Length) return false;
            disc[sector].CopyTo(Memory, (int)destination);
            return true;
        }
        public readonly byte ReadByte(uint address) => Memory[address];
        public readonly void CopyBytes(uint source, uint destination, uint count) =>
            Memory.AsSpan((int)source, (int)count).CopyTo(Memory.AsSpan((int)destination));
    }
}
