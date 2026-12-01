using System.Buffers.Binary;
using Amiga;
using Copper68k;
using CopperSFS;
using CopperSharp.Compiler;
using CopperStart.Dos;
using CopperStart.Exec.Tests;

namespace CopperFS.Native.Tests;

public sealed class NativeRamVolumeInstructionTests
{
    private const uint Load = 0x100000, Stack = 0x80000, Return = 0x1000;
    private const uint State = 0x2000, Backing = 0x4000;
    private const uint Boot = 0x6000, Root = 0x6200, Bitmap = 0x6400;

    [Fact]
    public void CompiledFormatterPublishesTheSameSparseDos1Sectors()
    {
        var image = M68kCompiler.Compile(new M68kCompilationRequest
        {
            AssemblyPath = typeof(NativeRamVolumeInstructionTests).Assembly.Location,
            EntryPoint = typeof(NativeRamVolumeInstructionTests).FullName + "::Format",
            ManagedAssemblyPaths = [typeof(NativeRamVolume).Assembly.Location,
                typeof(AmigaVolumeGeometry).Assembly.Location, typeof(APTR).Assembly.Location],
            IncludedExportNames = [],
            Cpu = M68kCpuTarget.M68000,
            RuntimeProfile = M68kRuntimeProfile.Freestanding,
            MemoryManagement = M68kMemoryManagement.None,
            ExceptionMode = M68kExceptionMode.Yolo,
            OutputFormat = M68kOutputFormat.Hunk,
            PeepholeOptimization = M68kPeepholeOptimizationMode.FixedPoint,
        });
        Assert.Empty(image.FrameworkAnalysis.ManagedAllocationSites);
        Assert.Empty(image.NativeCompatibility.ExternalNativeTargets);
        var bus = NativeParityBus.Load(image, Load);
        bus.WriteLong(Stack, Return);
        bus.WriteLong(Backing, Boot);
        bus.WriteLong(Backing + 880 * 4, Root);
        bus.WriteLong(Backing + 881 * 4, Bitmap);
        bus.Memory.AsSpan((int)Bitmap, 512).Fill(0xA5);
        using var cpu = M68kCoreFactory.Default.Create(M68kCpuModel.M68000, bus);
        cpu.Reset(Load + image.EntryPoint, Stack);
        for (var step = 0; step < 10000 && !cpu.State.Halted && cpu.State.ProgramCounter != Return; step++)
            cpu.ExecuteInstruction();
        Assert.Equal(Return, cpu.State.ProgramCounter);
        Assert.Equal(Stack + 4, cpu.State.A[7]);

        var boot = new byte[512];
        Put(boot, 0, 0x444F5301);
        var root = new byte[512];
        Put(root, 0, 2);
        Put(root, 12, 72);
        Put(root, 312, uint.MaxValue);
        Put(root, 316, 881);
        Put(root, 432, 0x0352414D);
        Put(root, 508, 1);
        Seal(root, 20);
        var bitmap = new byte[512];
        bitmap.AsSpan(4).Fill(0xFF);
        for (var block = 880; block <= 881; block++)
        {
            var bit = block - 2;
            var offset = 4 + bit / 32 * 4;
            var word = BinaryPrimitives.ReadUInt32BigEndian(bitmap.AsSpan(offset));
            Put(bitmap, offset, word & ~(1u << (bit % 32)));
        }
        Seal(bitmap, 0);
        Assert.Equal(boot, bus.Memory.AsSpan((int)Boot, 512).ToArray());
        Assert.Equal(root, bus.Memory.AsSpan((int)Root, 512).ToArray());
        Assert.Equal(bitmap, bus.Memory.AsSpan((int)Bitmap, 512).ToArray());
        Assert.Equal(Backing, bus.ReadLong(State + NativeAmigaFileSystem.RamBlocksOffset));
        Assert.Equal(0x444F5301u, bus.ReadLong(State + NativeAmigaFileSystem.DosTypeOffset));
        uint[] geometry = [1760, 512, 2, 512, 0, 0, 1, 0x7FFFFFFF, 1, 0xFFFFFFFE];
        for (var index = 0; index < geometry.Length; index++)
            Assert.Equal(geometry[index], bus.ReadLong(State + 1600 + (uint)index * 4));
        Assert.Equal(Boot, bus.ReadLong(Backing));
        Assert.Equal(Root, bus.ReadLong(Backing + 880 * 4));
        Assert.Equal(Bitmap, bus.ReadLong(Backing + 881 * 4));
        Assert.Equal(0u, bus.ReadLong(Backing + 882 * 4));
    }

    public static void Format() => NativeRamVolume.Initialize(APTR.FromPointer(State), APTR.FromPointer(Backing));

    private static void Put(byte[] block, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(block.AsSpan(offset), value);

    private static void Seal(byte[] block, int offset)
    {
        uint sum = 0;
        for (var i = 0; i < block.Length; i += sizeof(uint))
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(block.AsSpan(i)));
        Put(block, offset, unchecked(0u - sum));
    }
}
