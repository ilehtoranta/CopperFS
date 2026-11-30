using System.Text.Json;
using CopperSFS.Bench;
using CopperSFS.Check;

namespace CopperSFS.Tests;

public sealed class ImageCheckerCommandTests
{
    // The command runs in-process: no child process, no wall-clock timeout.
    private static (int Exit, string Output) Run(params string[] arguments)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        var exit = CheckCommand.Run(arguments, output, error);
        return (exit, output.ToString() + error);
    }

    [Fact]
    public async Task ChecksValidImageRejectsCorruptionAndNeverWritesTheInput()
    {
        var path = Path.Combine(Path.GetTempPath(), "CopperFS-check-" + Guid.NewGuid().ToString("N") + ".img");
        try
        {
            var image = StudyFixture.Empty(512, 128 * 1024);
            await File.WriteAllBytesAsync(path, image);
            var result = Run(path);
            Assert.Equal(0, result.Exit);
            using var report = JsonDocument.Parse(result.Output);
            Assert.True(report.RootElement.GetProperty("FreeBlocks").GetUInt32() > 0);
            Assert.Equal(image, await File.ReadAllBytesAsync(path));
            image[0] ^= 255;
            await File.WriteAllBytesAsync(path, image);
            result = Run(path);
            Assert.Equal(1, result.Exit);
            Assert.Equal(image, await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void MissingArgumentsReturnUsageError()
    {
        var result = Run();
        Assert.Equal(2, result.Exit);
        Assert.Contains("Usage:", result.Output);
    }
}
