using System.Text.Json;

namespace CopperFS.Kickstart.Tests;

// Original SmartFilesystem 1.279 is the reference for CopperSFS DOS packet
// behaviour on SFS\0 and SFS\2 media. Each probe phase runs once with the
// original handler and once with the candidate, on identical media bytes.
public static class SfsReference
{
    public const string Requirement = "Supply a licensed Kickstart 3.1 ROM, COPPERFS_ORIGINAL_SFS (SmartFilesystem 1.279), " +
        "COPPERFS_SFS_HANDLER (CopperSFS) and COPPERFS_SFS2_HANDLER (CopperSFS built with -Sfs2).";

    public static bool Available =>
        File.Exists(Environment.GetEnvironmentVariable("COPPERSHARP_KICKSTART31_ROM")) &&
        File.Exists(Environment.GetEnvironmentVariable("COPPERFS_ORIGINAL_SFS")) &&
        File.Exists(Environment.GetEnvironmentVariable("COPPERFS_SFS_HANDLER")) &&
        File.Exists(Environment.GetEnvironmentVariable("COPPERFS_SFS2_HANDLER"));

    public static string Original => Environment.GetEnvironmentVariable("COPPERFS_ORIGINAL_SFS")!;

    public static string Candidate(string media) =>
        Environment.GetEnvironmentVariable(media == "sfs" ? "COPPERFS_SFS_HANDLER" : "COPPERFS_SFS2_HANDLER")!;

    public static string Stem(string media) => media == "sfs" ? "Sfs" : "Sfs2";

    public static uint Kind(string media) => media == "sfs" ? 2u : 3u;

    public static byte[] Media(string media) => media == "sfs" ? ReadMedia.Sfs() : ReadMedia.Sfs2();

    public static string Root(string name, string media) =>
        Path.Combine(Environment.GetEnvironmentVariable("COPPERFS_SFS_REFERENCE_ARTIFACTS") is { Length: > 0 } configured
            ? configured : Path.Combine(Path.GetTempPath(), "copperfs-sfs-reference"), name, media);
}

public sealed class SfsReferenceFactAttribute : FactAttribute
{
    public SfsReferenceFactAttribute() { if (!SfsReference.Available) Skip = SfsReference.Requirement; }
}

public sealed class SfsReferenceTheoryAttribute : TheoryAttribute
{
    public SfsReferenceTheoryAttribute() { if (!SfsReference.Available) Skip = SfsReference.Requirement; }
}

public sealed partial class OriginalHandlerCorrectnessTests
{
    // Run the probe's setup phase with the original handler, then each phase
    // with both handlers on copies of the result. Returns the per-phase probe
    // words and the phases whose results differ.
    private async System.Threading.Tasks.Task<(Dictionary<string, Dictionary<string, uint[]>> Results, List<string> Mismatches)>
        CompareWithOriginalSfs(string name, string media, string probe, string? setup, IEnumerable<string> phases,
            Func<string, bool> writes, int words, byte[]? initial = null)
    {
        var root = SfsReference.Root(name, media);
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var profile = media == "sfs" ? "sfs" : "sfs2";
        var stem = SfsReference.Stem(media);
        var image = initial ?? SfsReference.Media(media);
        if (setup != null) image = await Run(root, profile, "original-" + setup.ToLowerInvariant(), SfsReference.Original, image, true,
            probe + "::" + stem + setup);
        var results = new Dictionary<string, Dictionary<string, uint[]>>();
        var mismatches = new List<string>();
        foreach (var phase in phases)
        {
            var arms = new Dictionary<string, uint[]>();
            foreach (var (arm, handler) in new[] { ("Original", SfsReference.Original), ("Copper", SfsReference.Candidate(media)) })
            {
                var label = arm.ToLowerInvariant() + "-" + phase.ToLowerInvariant();
                await Run(root, profile, label, handler, image, writes(phase), probe + "::" + stem + phase);
                arms[arm] = ProbeData(root, label).Take(words).ToArray();
                output.WriteLine($"{media} {phase} {arm}: " + string.Join(",", arms[arm]));
            }
            results[phase] = arms;
            if (!arms["Original"].SequenceEqual(arms["Copper"])) mismatches.Add(phase);
        }
        File.WriteAllText(Path.Combine(root, name + ".json"), JsonSerializer.Serialize(results, Json));
        return (results, mismatches);
    }

    // Which objects get a new modification date after create, write+close,
    // rename, protect, create+delete, mkdir and update (DateStampProbe words).
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalDateStamps(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("stamps", media, "DateStampProbe", null, [""], _ => true, 21);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279; see " + SfsReference.Root("stamps", media));
    }

    // Every notification SmartFilesystem 1.279 sends must also arrive from
    // CopperSFS (NotifyProbe bits). Extra signals only make a client re-read.
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsSendsEveryOriginalNotification(string media)
    {
        var (results, _) = await CompareWithOriginalSfs("notify", media, "NotifyProbe", null, [""], _ => true, NotifyProbe.Steps + 1);
        var original = results[""]["Original"]; var copper = results[""]["Copper"];
        Assert.True(original[0] == copper[0] && original.Zip(copper).All(pair => (pair.First & ~pair.Second) == 0),
            "SmartFilesystem 1.279 notified a watch CopperSFS did not; see " + SfsReference.Root("notify", media));
    }

    // Recycling on a volume SmartFilesystem 1.279 formatted (SfsRecycleProbe).
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalRecycling(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("recycle", media, "SfsRecycleProbe", "Format", ["Purge", "Names"], _ => true, 20);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279: " + string.Join(", ", mismatches) +
            "; see " + SfsReference.Root("recycle", media));
    }

    // Name-length limits: which lengths can be created, and whether names the
    // original created can be locked and deleted (SfsLimitProbe).
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalNameLimits(string media)
    {
        var (_, created) = await CompareWithOriginalSfs("limits-create", media, "SfsLimitProbe", null, ["Create"], _ => true, 12);
        var (_, used) = await CompareWithOriginalSfs("limits", media, "SfsLimitProbe", "Create", ["Use"], _ => true, 12);
        var mismatches = created.Concat(used).ToList();
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279: " + string.Join(", ", mismatches) +
            "; see " + SfsReference.Root("limits", media));
    }

    // ACTION_SET_DATE with the DateStamp in chip and fast memory (DateProbe).
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalSetDate(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("setdate", media, "DateProbe", "Setup", [""], _ => true, 21);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279; see " + SfsReference.Root("setdate", media));
    }

    // Lock and open-mode conflicts (LockProbe): MODE_READWRITE sharing, DupLock
    // and ParentDir of exclusive locks, renaming locked objects, CreateDir's lock.
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalLockRules(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("locks", media, "LockProbe", "Setup", [""], _ => true, 37);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279; see " + SfsReference.Root("locks", media));
    }

    // Hard and soft links: MakeLink results on fresh media, then lock, open,
    // examine, ReadLink, list and delete on links made by SmartFilesystem 1.279.
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalLinks(string media)
    {
        var (_, created) = await CompareWithOriginalSfs("links-create", media, "LinkProbe", null, ["Create"], _ => true, 8);
        var (_, used) = await CompareWithOriginalSfs("links", media, "LinkProbe", "Create",
            ["Inspect", "DeleteOriginal", "DeleteLink", "DirLink"], phase => phase != "Inspect", 28);
        var mismatches = created.Concat(used).ToList();
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279: " + string.Join(", ", mismatches) +
            "; see " + SfsReference.Root("links", media));
    }

    // ACTION_INHIBIT (InhibitProbe): lookups, opens, reads, Examine and Info
    // while inhibited, nesting, then both root blocks destroyed while inhibited.
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalInhibit(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("inhibit", media, "InhibitProbe", "Setup", ["", "Corrupt"], _ => true,
            InhibitProbe.Words);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279: " + string.Join(", ", mismatches) +
            "; see " + SfsReference.Root("inhibit", media));
    }

    // ACTION_FORMAT on SFS (FormatPacketProbe): refused while not inhibited,
    // with a lock held, then formatted; what DOS sees afterwards and on the
    // next boot. Blank: an all-zero partition, then formatted through DOS.
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalFormatPacket(string media)
    {
        var root = SfsReference.Root("formatpacket", media);
        if (Directory.Exists(root)) Directory.Delete(root, true);
        var stem = SfsReference.Stem(media);
        var image = await Run(root, media, "original-setup", SfsReference.Original, SfsReference.Media(media), true, "InhibitProbe::" + stem + "Setup");
        var blank = new byte[image.Length];
        var results = new Dictionary<string, uint[]>();
        foreach (var (arm, handler) in new[] { ("Original", SfsReference.Original), ("Copper", SfsReference.Candidate(media)) })
        {
            var label = arm.ToLowerInvariant();
            var formatted = await Run(root, media, label, handler, image, true, "FormatPacketProbe::" + stem);
            var words = ProbeData(root, label).Take(FormatPacketProbe.Words);
            await Run(root, media, label + "-use", handler, formatted, true, "FormatPacketProbe::" + stem + "Use");
            words = words.Concat(ProbeData(root, label + "-use").Take(4));
            await Run(root, media, label + "-blank", handler, blank, true, "FormatPacketProbe::" + stem + "Blank");
            results[arm] = words.Concat(ProbeData(root, label + "-blank").Take(15)).ToArray();
            output.WriteLine($"{media} {arm}: " + string.Join(",", results[arm]));
        }
        File.WriteAllText(Path.Combine(root, "formatpacket.json"), JsonSerializer.Serialize(results, Json));
        Assert.True(results["Original"].SequenceEqual(results["Copper"]), "Differs from SmartFilesystem 1.279; see " + root);
    }

    // ACTION_EXAMINE_ALL (ExAllProbe): ED_COMMENT, ED_TYPE across several calls,
    // ED_OWNER, a parsed pattern and a buffer too small for any record.
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalExAll(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("exall", media, "ExAllProbe", "Create", [""], _ => true, 40);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279; see " + SfsReference.Root("exall", media));
    }

    // ACTION_SERIALIZE_DISK and ACTION_DIE replies (MiscPacketProbe Lifecycle).
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalLifecyclePackets(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("lifecycle", media, "MiscPacketProbe", "Setup", ["Lifecycle"], _ => true, 5);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279; see " + SfsReference.Root("lifecycle", media));
    }

    // RENAME_DISK, SET_OWNER, WRITE_PROTECT, CHANGE_MODE and GET/FREE_DISK_FSSM
    // (MiscPacketProbe), then what a remount of the result shows.
    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalMiscPackets(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("misc", media, "MiscPacketProbe", "Setup", [""], _ => true, 24);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279; see " + SfsReference.Root("misc", media));
        // Remount each handler's result under both handlers: the new name and
        // owner are on disk in a form either one reads back the same way.
        var root = SfsReference.Root("misc", media);
        var stem = SfsReference.Stem(media);
        var checks = new List<uint[]>();
        foreach (var writer in new[] { "original", "copper" })
        {
            var written = File.ReadAllBytes(Path.Combine(root, writer + "-", "disk.hdf"));
            foreach (var (reader, handler) in new[] { ("original", SfsReference.Original), ("copper", SfsReference.Candidate(media)) })
            {
                var label = $"check-{writer}-{reader}";
                await Run(root, media, label, handler, written, false, "MiscPacketProbe::" + stem + "Check");
                checks.Add(ProbeData(root, label).Take(5).ToArray());
                output.WriteLine($"{media} {label}: " + string.Join(",", checks[^1]));
            }
        }
        Assert.All(checks, check => Assert.Equal(checks[0], check));
        Assert.Equal(0x00050007u, checks[0][4]);
        Assert.Equal(1u, checks[0][3]);
    }

    [SfsReferenceTheory]
    [InlineData("sfs")] [InlineData("sfs2")]
    public async System.Threading.Tasks.Task CopperSfsMatchesOriginalExNext(string media)
    {
        var (_, mismatches) = await CompareWithOriginalSfs("exnext", media, "ExNextProbe", "Create", ["Keys", "DeleteAll"], phase => phase != "Keys", 16);
        Assert.True(mismatches.Count == 0, "Differs from SmartFilesystem 1.279: " + string.Join(", ", mismatches) +
            "; see " + SfsReference.Root("exnext", media));
    }
}
