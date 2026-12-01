using System.Runtime.InteropServices;
using Amiga;
using CopperSFS;

namespace CopperStart.Dos;

/// <summary>Initializes caller-owned backing for the sparse DOS1 startup volume.</summary>
public static unsafe class NativeRamVolume
{
    public const uint DiskType = 0x444F5301;
    public const uint Blocks = 1760, BlockBytes = AmigaDosRootBlock512.Size;
    public const uint BootBlock = 0, RootBlock = (Blocks - 1 + Reserved) / 2, BitmapBlock = RootBlock + 1;

    private const uint Reserved = 2;
    private const uint HeaderType = 2, RootType = 1, BitmapValid = uint.MaxValue;
    private const uint PackedName = (3u << 24) | ('R' << 16) | ('A' << 8) | 'M';
    private const int BitmapWord = (int)(RootBlock - Reserved) / 32;
    private const uint UsedBits = (1u << (int)((RootBlock - Reserved) % 32)) |
        (1u << (int)((BitmapBlock - Reserved) % 32));

    [StructLayout(LayoutKind.Explicit, Pack = 2)]
    private struct MountFields
    {
        [FieldOffset(NativeAmigaFileSystem.DosTypeOffset)] public uint DosType;
        [FieldOffset(NativeAmigaFileSystem.PortOffset)] public APTR Port;
        [FieldOffset(NativeAmigaFileSystem.VolumeOffset)] public APTR Volume;
        [FieldOffset(NativeAmigaFileSystem.RamBlocksOffset)] public APTR Sectors;
    }

    /// <summary>The caller supplies zeroed mount state and boot/root sectors. The bitmap is overwritten in full.</summary>
    public static void Initialize(APTR state, APTR backing)
    {
        var mount = (MountFields*)state.Raw;
        var sectors = (APTR*)backing.Raw;
        mount->Sectors = backing;
        // The bootstrap volume has a fixed geometry and no backing device.
        NativeAmigaFileSystem.SetGeometry(state, new AmigaVolumeGeometry
        {
            BlockCount = Blocks,
            BlockBytes = BlockBytes,
            ReservedBlocks = Reserved,
            SectorBytes = BlockBytes,
            TrackBlocks = 1,
            MaxTransfer = int.MaxValue,
            BufferMemoryType = (uint)global::Amiga.Exec.MemoryFlags.Public,
            Mask = 0xFFFFFFFE,
        });
        mount->DosType = DiskType;
        ((AmigaDosBootHeader*)sectors[BootBlock].Raw)->DosType = DiskType;

        var root = (AmigaDosRootBlock512*)sectors[RootBlock].Raw;
        root->Type = HeaderType;
        root->HashTableSize = AmigaDosRootBlock512.HashSlots;
        root->BitmapFlag = BitmapValid;
        root->BitmapPages[0] = BitmapBlock;
        *(uint*)root->VolumeName = PackedName;
        root->SecondaryType = RootType;
        // All remaining words are zero in the newly allocated sector.
        root->Checksum = unchecked(0u - (HeaderType + AmigaDosRootBlock512.HashSlots +
            BitmapValid + BitmapBlock + PackedName + RootType));

        var bitmap = (AmigaDosBitmapBlock512*)sectors[BitmapBlock].Raw;
        var end = bitmap->FreeBlocks + AmigaDosBitmapBlock512.BitmapWords;
        for (var word = bitmap->FreeBlocks; word != end; word++) *word = uint.MaxValue;
        bitmap->FreeBlocks[BitmapWord] = uint.MaxValue & ~UsedBits;
        // Each all-ones word contributes -1 before withholding the root and bitmap.
        bitmap->Checksum = AmigaDosBitmapBlock512.BitmapWords + UsedBits;
    }

    public static void Attach(APTR state, APTR port, APTR volume)
    {
        var mount = (MountFields*)state.Raw;
        mount->Port = port;
        mount->Volume = volume;
    }
}
