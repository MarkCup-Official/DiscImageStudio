namespace DiscImageStudio.Dvd.PostProcessing;

// A WGD6 read plan contains physical, single-sector pieces. Logical offsets
// remain 64-bit even when a one-byte fragment puts the ZIP beyond 4 GiB.
internal readonly struct SectorLocation
{
    internal uint Lba { get; }
    internal long LogicalOffset { get; }
    internal uint LayoutSeed { get; }
#if !SETUP
    internal int Ordinal => (int)LogicalOffset;
#endif
    internal int ByteOffset => (int)(LayoutSeed & 0xffff);
    internal int ByteCount => (int)(LayoutSeed >> 16);

#if !SETUP
    internal SectorLocation(uint lba, int ordinal, uint layoutSeed = 0)
    {
        Lba = lba;
        LogicalOffset = ordinal;
        LayoutSeed = layoutSeed;
    }

#endif
    internal SectorLocation(uint lba, long logical, int start, int bytes)
    {
        Lba = lba;
        LogicalOffset = logical;
        LayoutSeed = (uint)(start | bytes << 16);
    }
}

#if !SETUP
/// <summary>Index a reproducible sequence of non-overlapping byte ranges in one or two DVD sectors.</summary>
internal readonly struct SectorFragmentLayout
{
    private readonly int _fragmentBytes;
    private readonly int _slots;
    private readonly int _firstSlot;
    private readonly int _step;
    private readonly int _leadingBytes;

    internal static int SlotCount(int fragmentBytes, bool crossSector)
        => crossSector ? (2 * WhiteCodec.Sector - fragmentBytes + 1) / fragmentBytes
            : WhiteCodec.Sector / fragmentBytes;

    internal SectorFragmentLayout(int fragmentBytes, uint seed, bool crossSector)
    {
        _fragmentBytes = fragmentBytes;
        _slots = SlotCount(fragmentBytes, crossSector);
        if (crossSector && fragmentBytes > 1)
        {
            // The first complete fragment straddles the physical sector boundary.
            int minimum = _slots == 1 ? WhiteCodec.Sector - fragmentBytes + 1 : 0;
            int leading = minimum + (int)(seed % (uint)(fragmentBytes - minimum));
            if ((WhiteCodec.Sector - leading) % fragmentBytes == 0)
                leading = (leading + 1) % fragmentBytes;
            _leadingBytes = leading;
            _firstSlot = (WhiteCodec.Sector - leading) / fragmentBytes;
        }
        else
        {
            _leadingBytes = (int)(seed % (uint)(WhiteCodec.Sector % fragmentBytes + 1));
            _firstSlot = (int)((seed >> 11) % (uint)_slots);
        }
        int step = (int)((seed >> 21) % (uint)_slots) + 1;
        while (GreatestCommonDivisor(step, _slots) != 1)
            step = step % _slots + 1;
        _step = step;
    }

    internal int Offset(int fragmentOrdinal)
        => _leadingBytes + (_firstSlot + fragmentOrdinal * _step) % _slots * _fragmentBytes;

    private static int GreatestCommonDivisor(int a, int b)
    {
        while (b != 0)
        {
            int remainder = a % b;
            a = b;
            b = remainder;
        }
        return a;
    }
}
#endif
