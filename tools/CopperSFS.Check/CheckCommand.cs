using System.Text.Json;

namespace CopperSFS.Check;

// Command-line entry point, callable in-process so tests need no child process.
public static class CheckCommand
{
    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error)
    {
        if (args.Count is < 1 or > 3)
        {
            error.WriteLine("Usage: CopperSFS.Check <raw-partition-image> [block-bytes=512] [reserved-blocks=1]");
            return 2;
        }
        try
        {
            using var input = File.OpenRead(args[0]);
            var report = SfsImageChecker.Check(input, args.Count > 1 ? int.Parse(args[1]) : 512,
                args.Count > 2 ? uint.Parse(args[2]) : 1);
            output.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or ArgumentException or FormatException or OverflowException)
        {
            error.WriteLine(failure.Message);
            return 1;
        }
    }
}
