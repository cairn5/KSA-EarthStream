namespace EarthStream.Bake.Tiff;

/// <summary>
/// Pixel to CRS affine, in the rasterio / GDAL convention: (col, row) are pixel-CORNER coordinates, so (0, 0) is the
/// top-left corner of the top-left pixel and the centre of pixel (i, j) is (i + 0.5, j + 0.5).
/// <code>x = A*col + B*row + C;   y = D*col + E*row + F</code>
/// Equal to rasterio's <c>dataset.transform</c> (a, b, c, d, e, f), and to GDAL's geotransform
/// (C, A, B, F, D, E). For PixelIsPoint files the half-pixel shift GDAL applies is already in it.
/// </summary>
public readonly record struct RasterTransform(double A, double B, double C, double D, double E, double F)
{
    /// <summary>CRS coordinates of pixel-corner coordinates (col, row).</summary>
    public (double X, double Y) PixelToCrs(double col, double row) => (A * col + B * row + C, D * col + E * row + F);

    /// <summary>CRS coordinates of the centre of pixel (i, j).</summary>
    public (double X, double Y) PixelCentre(int i, int j) => PixelToCrs(i + 0.5, j + 0.5);

    /// <summary>Pixel-corner coordinates (col, row) of a CRS point. Pixel index = floor of each.</summary>
    public (double Col, double Row) CrsToPixel(double x, double y)
    {
        double det = A * E - B * D;
        if (det == 0) throw new InvalidOperationException("degenerate raster transform");
        double dx = x - C, dy = y - F;
        return ((E * dx - B * dy) / det, (A * dy - D * dx) / det);
    }

    /// <summary>The transform of a raster whose pixels are <paramref name="sx"/> by <paramref name="sy"/> of this one's (same origin).</summary>
    public RasterTransform Scaled(double sx, double sy) => new(A * sx, B * sy, C, D * sx, E * sy, F);

    /// <summary>GDAL geotransform order: [C, A, B, F, D, E].</summary>
    public double[] ToGdal() => [C, A, B, F, D, E];

    /// <summary>True when there is no rotation or shear (B = D = 0).</summary>
    public bool IsNorthUp => B == 0 && D == 0;
}

/// <summary>The GeoKeyDirectory of a GeoTIFF (tag 34735) with its double and ASCII parameters resolved.</summary>
public sealed class GeoKeys
{
    public const int GTModelType = 1024, GTRasterType = 1025, GTCitation = 1026, GeographicType = 2048, ProjectedCSType = 3072;
    public const int UserDefined = 32767;

    public required IReadOnlyDictionary<int, int> Shorts { get; init; }
    public required IReadOnlyDictionary<int, double[]> Doubles { get; init; }
    public required IReadOnlyDictionary<int, string> Ascii { get; init; }

    /// <summary>GTModelTypeGeoKey: 1 projected, 2 geographic, 3 geocentric; null if absent.</summary>
    public int? ModelType => Shorts.TryGetValue(GTModelType, out var v) ? v : null;
    public GeoRasterType RasterType => Shorts.TryGetValue(GTRasterType, out var v) && v is 1 or 2 ? (GeoRasterType)v : GeoRasterType.Unknown;
    /// <summary>ProjectedCSTypeGeoKey (3072), null if absent or user-defined (32767).</summary>
    public int? ProjectedEpsg => Shorts.TryGetValue(ProjectedCSType, out var v) && v != UserDefined && v > 0 ? v : null;
    /// <summary>GeographicTypeGeoKey (2048), null if absent or user-defined (32767).</summary>
    public int? GeographicEpsg => Shorts.TryGetValue(GeographicType, out var v) && v != UserDefined && v > 0 ? v : null;
    /// <summary>The CRS EPSG code: the projected code if there is one, else the geographic one.</summary>
    public int? Epsg => ProjectedEpsg ?? (ModelType == 1 ? null : GeographicEpsg);

    internal static GeoKeys? Parse(TiffIfd ifd)
    {
        var dir = ifd.GetLongs(TiffTag.GeoKeyDirectory);
        if (dir == null || dir.Length < 4) return null;
        var doubles = ifd.GetDoubles(TiffTag.GeoDoubleParams) ?? [];
        var ascii = ifd.GetAscii(TiffTag.GeoAsciiParams) ?? "";
        var s = new Dictionary<int, int>();
        var d = new Dictionary<int, double[]>();
        var a = new Dictionary<int, string>();
        long n = dir[3];
        for (int k = 0; k < n && 4 + k * 4 + 3 < dir.Length; k++)
        {
            int id = (int)dir[4 + k * 4], loc = (int)dir[5 + k * 4], count = (int)dir[6 + k * 4], val = (int)dir[7 + k * 4];
            switch (loc)
            {
                case 0: s[id] = val; break;
                case TiffTag.GeoKeyDirectory:
                    if (val >= 0 && val < dir.Length) s[id] = (int)dir[val];
                    break;
                case TiffTag.GeoDoubleParams:
                    if (val >= 0 && count >= 0 && val + count <= doubles.Length) d[id] = doubles.AsSpan(val, count).ToArray();
                    break;
                case TiffTag.GeoAsciiParams:
                    if (val >= 0 && count >= 0 && val + count <= ascii.Length) a[id] = ascii.Substring(val, count).TrimEnd('|', '\0');
                    break;
            }
        }
        return new GeoKeys { Shorts = s, Doubles = d, Ascii = a };
    }

    /// <summary>
    /// The full-resolution transform from ModelTransformation or ModelTiepoint + ModelPixelScale, following GDAL:
    /// for PixelIsPoint the tie point names a pixel centre, so the origin moves half a pixel up and left.
    /// Null when the IFD has no usable georeferencing (e.g. several tie points and no scale: GCPs).
    /// </summary>
    internal static RasterTransform? Transform(TiffIfd ifd, GeoRasterType rasterType)
    {
        RasterTransform t;
        var m = ifd.GetDoubles(TiffTag.ModelTransformation);
        var tie = ifd.GetDoubles(TiffTag.ModelTiepoint);
        var scale = ifd.GetDoubles(TiffTag.ModelPixelScale);
        if (m != null && m.Length >= 16)
        {
            t = new RasterTransform(m[0], m[1], m[3], m[4], m[5], m[7]);
        }
        else if (tie != null && tie.Length >= 6 && scale != null && scale.Length >= 2)
        {
            double a = scale[0], e = -scale[1];
            t = new RasterTransform(a, 0, tie[3] - tie[0] * a, 0, e, tie[4] - tie[1] * e);
        }
        else return null;

        if (rasterType == GeoRasterType.PixelIsPoint)
            t = t with { C = t.C - (t.A * 0.5 + t.B * 0.5), F = t.F - (t.D * 0.5 + t.E * 0.5) };
        return t;
    }
}
