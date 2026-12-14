namespace DiscImageStudio.Dvd.PostProcessing;

/// <summary>One eligibility bit per DVD sector. Never approximate a write by its centre point.</summary>
internal static class WriteRegion
{
    internal static bool Restricted(DvdDataReplacementRequest request)
        => request.StartPercent != 0 || request.EndPercent != 100 || request.SafeZones?.Count > 0
            || request.ProtectionMask != null;

    internal static void Validate(DvdDataReplacementRequest request)
    {
        if (!(request.StartPercent >= 0 && request.StartPercent < request.EndPercent && request.EndPercent <= 100))
            throw new ArgumentException("Write radii must satisfy 0 ≤ start < end ≤ 100%.");
        foreach (var zone in request.SafeZones ?? [])
            if (!(zone.Left >= 0 && zone.Left < zone.Right && zone.Right <= 100 &&
                  zone.Top >= 0 && zone.Top < zone.Bottom && zone.Bottom <= 100))
                throw new ArgumentException("Invalid safe zone. Use left,top,right,bottom percentages within 0–100.");
    }

    internal static byte[]? Create(GameIndex g, DvdDataReplacementRequest request, CancellationToken cancel)
    {
        if (!Restricted(request))
            return null;

        var map = new SpiralMap(g);
        double step = map.Geometry.TrackLengthMm / g.Sectors;
        double range = g.Outer - g.Inner;
        uint first = request.StartPercent == 0 ? 0 :
            (uint)Math.Ceiling(map.Geometry.ArcLengthAtRadius(g.Inner + range * request.StartPercent / 100) / step);
        uint end = request.EndPercent == 100 ? g.Sectors :
            (uint)Math.Floor(map.Geometry.ArcLengthAtRadius(g.Inner + range * request.EndPercent / 100) / step);

        if (end < g.MetadataEnd)
            throw new IOException("写入范围过小，无法容纳文件系统、读取程序和索引。");
        var zones = request.SafeZones?.ToArray() ?? [];
        var bits = new byte[DiscLayout.Sectors((g.Sectors + 7) / 8) * WhiteCodec.Sector];
        // The mask governs payload placement and read protection only. DiscLayout
        // writes the inner filesystem, reader and index independently of this mask.
        var previous = map.Geometry.AtArcLengthFast(first * step);
        for (uint lba = first; lba < end; lba++)
        {
            if ((lba & 4095) == 0)
                cancel.ThrowIfCancellationRequested();
            if (zones.Length != 0 || request.ProtectionMask != null)
            {
                var next = map.Geometry.AtArcLengthFast((lba + 1) * step);
                bool blocked = Intersects(map, zones, request.ProtectionMask, previous, next);
                previous = next;
                if (blocked)
                    continue;
            }
            bits[lba >> 3] |= (byte)(1 << (int)(lba & 7));
        }
        return bits;
    }

    // Bound the whole spiral arc by its monotone radius interval and exact sin/cos
    // extrema, including quadrant crossings. Split ambiguous boundary cells to avoid
    // wasting most of a sector's bounding box near the corners of a selection.
    private static bool Intersects(SpiralMap map, DvdSafeZone[] zones, DvdProtectionMask? mask,
        (double Radius, double Angle) a, (double Radius, double Angle) b)
    {
        double scale = 50 / map.Geometry.OuterRadiusMm;
        double inner = a.Radius * scale, outer = b.Radius * scale;
        double direction = map.YDown ? 1 : -1;
        (double sinA, double cosA) = Math.SinCos(a.Angle);
        (double sinB, double cosB) = Math.SinCos(b.Angle);
        double xMin = Math.Min(cosA, cosB), xMax = Math.Max(cosA, cosB);
        double yMin = Math.Min(direction * sinA, direction * sinB), yMax = Math.Max(direction * sinA, direction * sinB);
        long quadrant = (long)Math.Ceiling(a.Angle / (Math.PI / 2));
        for (int i = 0; i < 4 && (quadrant + i) * (Math.PI / 2) <= b.Angle; i++)
        {
            switch ((quadrant + i) & 3)
            {
                case 0: xMax = 1; break;
                case 1: if (map.YDown) yMax = 1; else yMin = -1; break;
                case 2: xMin = -1; break;
                case 3: if (map.YDown) yMin = -1; else yMax = 1; break;
            }
        }
        // Cover half a pixel at the editor resolution, including rounding error.
        const double pad = 50.0 / DvdProtectionMask.Size + 0.001;
        double left = 50 + xMin * (xMin < 0 ? outer : inner) - pad;
        double right = 50 + xMax * (xMax > 0 ? outer : inner) + pad;
        double top = 50 + yMin * (yMin < 0 ? outer : inner) - pad;
        double bottom = 50 + yMax * (yMax > 0 ? outer : inner) + pad;
        bool filled = false;
        bool hit = mask != null && mask.Intersects(left, top, right, bottom, out filled);
        if (filled)
            return true;
        foreach (var zone in zones)
        {
            if (right < zone.Left || left > zone.Right || bottom < zone.Top || top > zone.Bottom)
                continue;
            if (left >= zone.Left && right <= zone.Right && top >= zone.Top && bottom <= zone.Bottom)
                return true;
            hit = true;
            break;
        }
        if (!hit || b.Angle - a.Angle < 0.002)
            return hit;
        double radius = (a.Radius + b.Radius) / 2;
        if (radius <= a.Radius || radius >= b.Radius)
            return true;
        var mid = (radius, map.Geometry.AngleAtRadius(radius));
        return Intersects(map, zones, mask, a, mid) || Intersects(map, zones, mask, mid, b);
    }
}
