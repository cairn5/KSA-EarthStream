namespace EarthStream.Bake.Geo;

/// <summary>Datum shift between page lat/lon (WGS84, taken as ITRF2014) and a source's datum; mirrors datum.py's SHIFTS.</summary>
public enum DatumShift
{
    /// <summary>"none": page lat/lon go straight into the source CRS's projection (PROJ's null shift to NAD83).</summary>
    None,

    /// <summary>"itrf2014_to_nad83_2011": the time-dependent Helmert EPSG:9000 -> EPSG:6318 at the imagery epoch, then the projection.</summary>
    Itrf2014ToNad83_2011,

    /// <summary>ITRF2014 to NZGD2000 at the imagery epoch through LINZ's deformation model (<see cref="NzgdDeformation"/>), then the projection.</summary>
    Itrf2014ToNzgd2000,
}

/// <summary>
/// Page (WGS84) lat/lon to and from one source raster's CRS, with an explicit datum shift. C# twin of
/// <c>tools/baker/esbaker/datum.py</c>'s <c>Georef</c>, which uses pyproj:
/// <list type="bullet">
/// <item><see cref="DatumShift.None"/>: the CRS's projection applied to WGS84 lat/lon as they are (EPSG:4326 is the identity).</item>
/// <item><see cref="DatumShift.Itrf2014ToNad83_2011"/>: lat/lon, height 0, on GRS80 -> geocentric -> Helmert at <see cref="Epoch"/>
/// -> geodetic on GRS80 (height dropped) -> the CRS's projection as a pure conversion on its own datum.
/// The inverse runs the same steps backwards (projection inverse, then height 0 again, then the reverse Helmert).</item>
/// </list>
/// Thread-safe and immutable.
/// </summary>
public sealed class Georef
{
    public Georef(int epsg, DatumShift shift = DatumShift.None, double? epoch = null)
        : this(Geo.Crs.FromEpsg(epsg), shift, epoch) { }

    public Georef(ICrs crs, DatumShift shift = DatumShift.None, double? epoch = null)
    {
        if (shift != DatumShift.None && epoch is null)
            throw new ArgumentException("a time-dependent datum shift needs an epoch (decimal year)", nameof(epoch));
        if (epoch is { } e && !double.IsFinite(e)) throw new ArgumentOutOfRangeException(nameof(epoch));
        Crs = crs;
        Shift = shift;
        Epoch = shift == DatumShift.None ? null : epoch;
    }

    public ICrs Crs { get; }
    public DatumShift Shift { get; }

    /// <summary>Decimal year at which the time-dependent shift is evaluated; null when <see cref="Shift"/> is None.</summary>
    public double? Epoch { get; }

    /// <summary>True when source coordinates are page lat/lon unchanged (EPSG:4326, no shift).</summary>
    public bool IsIdentity => Shift == DatumShift.None && Crs.IsGeographic;

    /// <summary>Page WGS84 lat/lon (degrees) to source (x, y). For EPSG:4326, x = lon and y = lat.</summary>
    public (double X, double Y) ToSource(double latDeg, double lonDeg)
    {
        if (Shift == DatumShift.None) return Crs.Forward(latDeg, lonDeg);
        var (la, lo) = ShiftForward(latDeg, lonDeg);
        return Crs.Forward(la, lo);
    }

    /// <summary>Source (x, y) to page WGS84 lat/lon (degrees, lon in [-180, 180)).</summary>
    public (double LatDeg, double LonDeg) FromSource(double x, double y)
    {
        var (la, lo) = Crs.Inverse(x, y);
        return Shift == DatumShift.None ? (la, lo) : ShiftReverse(la, lo);
    }

    /// <summary>The datum shift alone: ITRF2014 lat/lon to NAD83(2011) lat/lon (degrees) at <see cref="Epoch"/>. Identity when no shift.</summary>
    public (double LatDeg, double LonDeg) ShiftForward(double latDeg, double lonDeg)
    {
        if (Shift == DatumShift.None) return (latDeg, lonDeg);
        if (Shift == DatumShift.Itrf2014ToNzgd2000) return NzgdDeformation.Forward(latDeg, lonDeg, Epoch!.Value);
        var g = Ellipsoid.Grs80;
        var (x, y, z) = g.ToGeocentric(latDeg, lonDeg, 0.0);
        var (x2, y2, z2) = TimeDependentHelmert.Itrf2014ToNad83_2011.Forward(x, y, z, Epoch!.Value);
        var (la, lo, _) = g.FromGeocentric(x2, y2, z2);
        return (la, lo);
    }

    /// <summary>Inverse of <see cref="ShiftForward"/>: NAD83(2011) lat/lon (height 0) to ITRF2014 lat/lon.</summary>
    public (double LatDeg, double LonDeg) ShiftReverse(double latDeg, double lonDeg)
    {
        if (Shift == DatumShift.None) return (latDeg, lonDeg);
        if (Shift == DatumShift.Itrf2014ToNzgd2000) return NzgdDeformation.Reverse(latDeg, lonDeg, Epoch!.Value);
        var g = Ellipsoid.Grs80;
        var (x, y, z) = g.ToGeocentric(latDeg, lonDeg, 0.0);
        var (x2, y2, z2) = TimeDependentHelmert.Itrf2014ToNad83_2011.Reverse(x, y, z, Epoch!.Value);
        var (la, lo, _) = g.FromGeocentric(x2, y2, z2);
        return (la, lo);
    }

    public override string ToString() => Shift == DatumShift.None
        ? $"Georef(EPSG:{Crs.Epsg})"
        : $"Georef(EPSG:{Crs.Epsg}, {Shift} @ {Epoch})";
}
