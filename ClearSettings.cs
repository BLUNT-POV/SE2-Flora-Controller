namespace SE2FloraController;

/// <summary>
/// What one Flora Controller is set to clear. Saved inside the block's own name as zero-width
/// characters: nothing to see in the terminal, but it is stored in the world, copied with
/// blueprints, and harmless without the plugin.
/// </summary>
internal readonly record struct ClearSettings(bool On, int Distance, bool Solid = true, bool Soft = false, bool Old = false)
{
    public const int MinDistance = 0, MaxDistance = 125;   // 0: only with De-Activated (Activate at 0 gives everything back)
    /// <summary>A freshly placed block starts De-Activated (20 m, solid flora): nothing is cleared before
    /// the player has seen the range and pressed Activate.</summary>
    public static readonly ClearSettings Default = new(false, 20);

    // Old: last saved by a version that left cleared plants on the game's destroyed list. Such a block
    // takes over the destroyed plants in its area once (see Clearing), then loses the mark.

    private const char Edge = '\u2060', Zero = '\u200B', One = '\u200C';
    private const int Bits = 13, OldBits = 12; // soft only (new in 13), on, whole structure (always 1 now, ignored), soft flora too, not old, 8 bits of distance (bits that did not exist yet were always 0)

    public static bool TryRead(string? name, out ClearSettings settings)
    {
        settings = Default;
        int start = name?.IndexOf(Edge) ?? -1;
        int bits = start < 0 ? 0 : name!.IndexOf(Edge, start + 1) - start - 1;
        if (bits != Bits && bits != OldBits)
            return false;
        int value = 0;
        for (int i = 0; i < bits; i++)
        {
            char c = name![start + 1 + i];
            if (c != Zero && c != One)
                return false;
            value = (value << 1) | (c == One ? 1 : 0);
        }
        settings = new((value >> 11 & 1) != 0, Math.Clamp(value & 255, MinDistance, MaxDistance), Solid: (value >> 12 & 1) == 0, Soft: (value >> 9 & 1) != 0, Old: (value >> 8 & 1) == 0);
        return true;
    }

    public string WriteTo(string? name)
    {
        var sb = new System.Text.StringBuilder();
        foreach (char c in name ?? "")
            if (c != Edge && c != Zero && c != One)
                sb.Append(c);
        int value = (Solid ? 0 : 1 << 12) | (On ? 1 << 11 : 0) | 1 << 10 | (Soft ? 1 << 9 : 0) | (Old ? 0 : 1 << 8) | Math.Clamp(Distance, MinDistance, MaxDistance);
        sb.Append(Edge);
        for (int i = Bits - 1; i >= 0; i--)
            sb.Append((value >> i & 1) != 0 ? One : Zero);
        return sb.Append(Edge).ToString();
    }
}
