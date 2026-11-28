namespace CopperIso9660;

/// <summary>Sector I/O and caller-owned memory for a single mounted disc.</summary>
public interface IIso9660Platform
{
    bool ReadSector(uint sector, uint destination);
    byte ReadByte(uint address);
    void CopyBytes(uint source, uint destination, uint count);
}

public enum IsoResult
{
    Ok,
    End,
    NotFound,
    IoError,
    InvalidDisc,
    Unsupported,
    WrongType
}

public readonly struct IsoExtent(uint sector, uint length, byte flags)
{
    public readonly uint Sector = sector;
    public readonly uint Length = length;
    public readonly byte Flags = flags;
    public bool IsDirectory => (Flags & 2) != 0;
}

public readonly struct IsoVolume(uint sectorCount, IsoExtent root)
{
    public readonly uint SectorCount = sectorCount;
    public readonly IsoExtent Root = root;
}

/// <summary>Read-only ISO 9660 primary volume support with 2048-byte logical blocks.</summary>
public static class Iso9660
{
    public const int SectorBytes = 2048;
    private const uint SectorMask = SectorBytes - 1;
    private const uint DirectoryHeaderBytes = 33;

    /// <summary>Find the primary descriptor. Scratch holds one sector. The descriptor remains in scratch on success.</summary>
    public static IsoResult Mount<T>(ref T io, uint mediaSectors, uint scratch, out IsoVolume volume)
        where T : struct, IIso9660Platform
    {
        volume = default;
        for (uint sector = 16; sector < mediaSectors; sector++)
        {
            if (!io.ReadSector(sector, scratch)) return IsoResult.IoError;
            if (io.ReadByte(scratch + 1) != (byte)'C' || io.ReadByte(scratch + 2) != (byte)'D' ||
                io.ReadByte(scratch + 3) != (byte)'0' || io.ReadByte(scratch + 4) != (byte)'0' ||
                io.ReadByte(scratch + 5) != (byte)'1' || io.ReadByte(scratch + 6) != 1)
                return IsoResult.InvalidDisc;
            var kind = io.ReadByte(scratch);
            if (kind == 255) return IsoResult.InvalidDisc;
            if (kind != 1) continue;

            if (!ReadBoth16(ref io, scratch + 128, out var blockBytes) ||
                !ReadBoth16(ref io, scratch + 120, out var volumes) ||
                !ReadBoth32(ref io, scratch + 80, out var sectors) ||
                sectors > mediaSectors || sectors <= sector)
                return IsoResult.InvalidDisc;
            if (blockBytes != SectorBytes || volumes != 1) return IsoResult.Unsupported;
            var record = scratch + 156;
            if (io.ReadByte(record) != 34 || io.ReadByte(record + 32) != 1 || io.ReadByte(record + 33) != 0)
                return IsoResult.InvalidDisc;
            var result = DecodeExtent(ref io, record, sectors, out var root);
            if (result != IsoResult.Ok) return result;
            if (!root.IsDirectory || root.Length == 0) return IsoResult.InvalidDisc;
            volume = new IsoVolume(sectors, root);
            return IsoResult.Ok;
        }
        return IsoResult.InvalidDisc;
    }

    /// <summary>Read the next visible child. Its filename resides in scratch until the next sector read.</summary>
    public static IsoResult Next<T>(ref T io, in IsoVolume volume, in IsoExtent directory,
        uint scratch, ref uint cursor, out IsoExtent child, out uint name, out uint nameLength)
        where T : struct, IIso9660Platform
    {
        var cachedSector = uint.MaxValue;
        return ReadNext(ref io, in volume, in directory, scratch, ref cursor, ref cachedSector,
            out child, out name, out nameLength);
    }

    /// <summary>Look up one component using ASCII case folding and optional ISO filename versions.</summary>
    public static IsoResult Find<T>(ref T io, in IsoVolume volume, in IsoExtent directory,
        uint scratch, uint component, uint length, out IsoExtent child) where T : struct, IIso9660Platform
        => FindEntry(ref io, in volume, in directory, scratch, component, length, out child, out _, out _);

    /// <summary>Look up a child and return its original identifier in the borrowed sector.</summary>
    public static IsoResult FindEntry<T>(ref T io, in IsoVolume volume, in IsoExtent directory,
        uint scratch, uint component, uint length, out IsoExtent child, out uint name, out uint nameLength)
        where T : struct, IIso9660Platform
    {
        uint cursor = 0, cachedSector = uint.MaxValue;
        while (true)
        {
            var result = ReadNext(ref io, in volume, in directory, scratch, ref cursor, ref cachedSector,
                out child, out name, out nameLength);
            if (result == IsoResult.End) return IsoResult.NotFound;
            if (result != IsoResult.Ok && result != IsoResult.Unsupported) return result;
            if (name == 0) return result;
            if (SameName(ref io, component, length, name, nameLength)) return result;
        }
    }

    public static uint DisplayNameLength<T>(ref T io, uint name, uint length) where T : struct, IIso9660Platform
    {
        uint end = length;
        while (end > 0 && io.ReadByte(name + end - 1) is >= (byte)'0' and <= (byte)'9') end--;
        if (end == length || end == 0 || io.ReadByte(name + end - 1) != (byte)';') return length;
        end--;
        if (end > 0 && io.ReadByte(name + end - 1) == (byte)'.') end--;
        return end;
    }

    /// <summary>Read the requested file slice, returning the completed prefix on an I/O error.</summary>
    public static IsoResult Read<T>(ref T io, in IsoVolume volume, in IsoExtent file,
        uint offset, uint destination, uint count, uint scratch, out uint actual) where T : struct, IIso9660Platform
    {
        actual = 0;
        if (file.IsDirectory) return IsoResult.WrongType;
        if (!ContainsExtent(volume.SectorCount, file.Sector, file.Length)) return IsoResult.InvalidDisc;
        if ((file.Flags & 0x80) != 0) return IsoResult.Unsupported;
        if (offset >= file.Length) return IsoResult.Ok;
        var available = file.Length - offset;
        if (count > available) count = available;
        while (actual < count)
        {
            var sector = file.Sector + (offset >> 11);
            var within = offset & SectorMask;
            if (!io.ReadSector(sector, scratch)) return IsoResult.IoError;
            var bytes = (uint)SectorBytes - within;
            if (bytes > count - actual) bytes = count - actual;
            io.CopyBytes(scratch + within, destination + actual, bytes);
            offset += bytes;
            actual += bytes;
        }
        return IsoResult.Ok;
    }

    private static IsoResult ReadNext<T>(ref T io, in IsoVolume volume, in IsoExtent directory,
        uint scratch, ref uint cursor, ref uint cachedSector, out IsoExtent child, out uint name,
        out uint nameLength) where T : struct, IIso9660Platform
    {
        child = default;
        name = nameLength = 0;
        if (!directory.IsDirectory) return IsoResult.WrongType;
        if (!ContainsExtent(volume.SectorCount, directory.Sector, directory.Length)) return IsoResult.InvalidDisc;
        while (cursor < directory.Length)
        {
            var sector = directory.Sector + (cursor >> 11);
            if (sector != cachedSector)
            {
                if (!io.ReadSector(sector, scratch)) return IsoResult.IoError;
                cachedSector = sector;
            }
            var within = cursor & SectorMask;
            var remaining = (uint)SectorBytes - within;
            var record = scratch + within;
            uint recordBytes = io.ReadByte(record);
            if (recordBytes == 0)
            {
                if (remaining >= directory.Length - cursor) break;
                cursor += remaining;
                continue;
            }
            if (recordBytes < 34 || (recordBytes & 1) != 0 || recordBytes > remaining ||
                recordBytes > directory.Length - cursor)
                return IsoResult.InvalidDisc;
            uint identifierBytes = io.ReadByte(record + 32);
            if (identifierBytes == 0 || DirectoryHeaderBytes + identifierBytes + (1 - (identifierBytes & 1)) > recordBytes)
                return IsoResult.InvalidDisc;
            cursor += recordBytes;
            var identifier = record + DirectoryHeaderBytes;
            if ((identifierBytes == 1 && io.ReadByte(identifier) <= 1) || (io.ReadByte(record + 25) & 4) != 0)
                continue;
            name = identifier;
            nameLength = identifierBytes;
            return DecodeExtent(ref io, record, volume.SectorCount, out child);
        }
        cursor = directory.Length;
        return IsoResult.End;
    }

    private static IsoResult DecodeExtent<T>(ref T io, uint record, uint sectors, out IsoExtent extent)
        where T : struct, IIso9660Platform
    {
        extent = default;
        if (!ReadBoth32(ref io, record + 2, out var sector) ||
            !ReadBoth32(ref io, record + 10, out var length) ||
            !ReadBoth16(ref io, record + 28, out var sequence) || sector > sectors)
            return IsoResult.InvalidDisc;
        uint attributes = io.ReadByte(record + 1);
        if (attributes > sectors - sector || !ContainsExtent(sectors, sector + attributes, length))
            return IsoResult.InvalidDisc;
        var flags = io.ReadByte(record + 25);
        // Some single-volume CD32 masters leave the directory sequence field
        // zero. The only accessible volume is still the primary volume.
        if (sequence > 1 || (flags & 0x80) != 0 || io.ReadByte(record + 26) != 0 || io.ReadByte(record + 27) != 0)
            return IsoResult.Unsupported;
        extent = new IsoExtent(sector + attributes, length, flags);
        return IsoResult.Ok;
    }

    private static bool ContainsExtent(uint sectors, uint start, uint length) =>
        start <= sectors && ((length >> 11) + ((length & SectorMask) == 0 ? 0u : 1u)) <= sectors - start;

    private static bool SameName<T>(ref T io, uint component, uint length, uint name, uint nameLength)
        where T : struct, IIso9660Platform
    {
        var matching = true;
        var common = length < nameLength ? length : nameLength;
        for (uint i = 0; i < common; i++)
        {
            if (Fold(io.ReadByte(component + i)) == Fold(io.ReadByte(name + i))) continue;
            matching = false;
            break;
        }
        if (!matching) return false;
        if (length == nameLength) return true;
        if (length > nameLength) return false;
        var suffix = length;
        if (io.ReadByte(name + suffix) == (byte)'.') suffix++;
        if (suffix == nameLength || io.ReadByte(name + suffix) != (byte)';' || ++suffix == nameLength) return false;
        for (; suffix < nameLength; suffix++)
            if (io.ReadByte(name + suffix) is < (byte)'0' or > (byte)'9') return false;
        return true;
    }

    private static byte Fold(byte value) => value is >= (byte)'a' and <= (byte)'z' ? (byte)(value - 32) : value;

    private static bool ReadBoth16<T>(ref T io, uint address, out uint value) where T : struct, IIso9660Platform
    {
        value = (uint)(io.ReadByte(address) | (io.ReadByte(address + 1) << 8));
        return value == (uint)((io.ReadByte(address + 2) << 8) | io.ReadByte(address + 3));
    }

    private static bool ReadBoth32<T>(ref T io, uint address, out uint value) where T : struct, IIso9660Platform
    {
        value = io.ReadByte(address) | ((uint)io.ReadByte(address + 1) << 8) |
            ((uint)io.ReadByte(address + 2) << 16) | ((uint)io.ReadByte(address + 3) << 24);
        return value == (((uint)io.ReadByte(address + 4) << 24) | ((uint)io.ReadByte(address + 5) << 16) |
            ((uint)io.ReadByte(address + 6) << 8) | io.ReadByte(address + 7));
    }
}
