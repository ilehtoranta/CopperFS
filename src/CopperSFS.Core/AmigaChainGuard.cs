namespace CopperSFS;

/// <summary>
/// Bounds traversal of on-disk structures that a damaged or hostile image can
/// make cyclic: linked container chains, extent chains and hash chains.
/// Brent's cycle detection with two words of caller-owned state: a chain that
/// revisits a key is reported within about twice its cycle length plus its
/// tail, instead of after BlockCount steps. Zero is the chain terminator and
/// never a key.
/// </summary>
internal struct AmigaChainGuard
{
    /// <summary>Deepest node-index or extent B-tree SmartFilesystem builds is far below this.</summary>
    internal const uint MaxTreeDepth = 32;

    private uint saved, power, steps;

    /// <summary>True when <paramref name="key"/> closes a cycle.</summary>
    internal bool Repeats(uint key)
    {
        if (key == saved && power != 0) return true;
        if (steps == power)
        {
            saved = key; power = power == 0 ? 1u : power << 1; steps = 0;
        }
        else steps++;
        return false;
    }
}
