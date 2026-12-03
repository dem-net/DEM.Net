using System;
using System.Collections.Generic;

namespace DEM.Net.Core.Panorama;

/// <summary>Key of a XYZ tile.</summary>
public readonly record struct TileKey(int Z, int X, int Y)
{
    public override string ToString() => $"{Z}/{X}/{Y}";
}

/// <summary>
/// A decoded Mapterhorn tile with its hillshade and slope, computed once per tile (the sun is fixed).
/// Arrays are shared between requests through the tile cache: never modified.
/// </summary>
public sealed class TerrainTile
{
    /// <summary>Sun of the shaded relief: north-west, 40° high, like a hillshade and the 3D viewer.</summary>
    public const double SunAzimuth = 315, SunElevation = 40;

    public TileKey Key { get; }
    public int Size { get; }
    public float[] Heights { get; }
    /// <summary>Lambert lighting, 0–255.</summary>
    public byte[] Shade { get; }
    /// <summary>Slope, degrees (0–90).</summary>
    public byte[] Slope { get; }

    public long SizeBytes => Heights.Length * (sizeof(float) + 2L);

    public TerrainTile(TileKey key, float[] heights, int size)
    {
        Key = key;
        Size = size;
        Heights = heights;
        Shade = new byte[heights.Length];
        Slope = new byte[heights.Length];
        ComputeShading();
    }

    /// <summary>Horn's method, one-sided at the tile edges.</summary>
    private void ComputeShading()
    {
        int n = Size;
        double az = SunAzimuth * PanoramaGeometry.DegToRad, el = SunElevation * PanoramaGeometry.DegToRad;
        double sx = Math.Cos(el) * Math.Sin(az), sn = Math.Cos(el) * Math.Cos(az), sz = Math.Sin(el);
        double equatorPixel = WebMercatorTiles.TileSizeMeters(Key.Z) / n;
        double worldPixels = (double)(1L << Key.Z) * n;

        for (int r = 0; r < n; r++)
        {
            // latitude of the row centre
            double v = (Key.Y * (double)n + r + 0.5) / worldPixels;
            double lat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * v)));
            double pixel = equatorPixel * Math.Cos(lat);
            int r0 = Math.Max(0, r - 1), r1 = Math.Min(n - 1, r + 1);

            for (int c = 0; c < n; c++)
            {
                int c0 = Math.Max(0, c - 1), c1 = Math.Min(n - 1, c + 1);
                float H(int rr, int cc) => Heights[rr * n + cc];

                double dx = ((H(r0, c1) + 2 * H(r, c1) + H(r1, c1)) - (H(r0, c0) + 2 * H(r, c0) + H(r1, c0)))
                    / (4 * pixel * (c1 - c0));
                // rows go south: north gradient is minus the row gradient
                double dn = -((H(r1, c0) + 2 * H(r1, c) + H(r1, c1)) - (H(r0, c0) + 2 * H(r0, c) + H(r0, c1)))
                    / (4 * pixel * (r1 - r0));

                double norm = Math.Sqrt(1 + dx * dx + dn * dn);
                double lambert = (-dx * sx - dn * sn + sz) / norm;
                int i = r * n + c;
                Shade[i] = (byte)Math.Clamp(lambert * 255 + 0.5, 0, 255);
                Slope[i] = (byte)Math.Clamp(Math.Acos(1 / norm) * PanoramaGeometry.RadToDeg + 0.5, 0, 90);
            }
        }
    }
}

/// <summary>Terrain of one panorama: the tiles it needs, bilinear sampling across tile edges.</summary>
public sealed class TerrainTileSet(IReadOnlyDictionary<TileKey, TerrainTile> tiles) : IPanoramaTerrain
{
    public int Count => tiles.Count;

    public bool TrySample(double u, double v, int zoom, out TerrainSample sample)
    {
        object? hint = null;
        return TrySample(u, v, zoom, ref hint, out sample);
    }

    /// <summary>
    /// Consecutive samples of a ray are mostly in the same tile: <paramref name="hint"/> keeps the last one, so the
    /// dictionary is skipped. One hint per ray (the set is shared between threads).
    /// </summary>
    public bool TrySample(double u, double v, int zoom, ref object? hint, out TerrainSample sample)
    {
        sample = default;
        long world = 1L << zoom;
        const int size = PanoramaLod.TerrainTileSize;
        double px = u * world * size - 0.5, py = v * world * size - 0.5;
        long ix = (long)Math.Floor(px), iy = (long)Math.Floor(py);
        double fx = px - ix, fy = py - iy;

        long tx = Math.Clamp(ix >= 0 ? ix / size : -1, 0, world - 1), ty = Math.Clamp(iy >= 0 ? iy / size : -1, 0, world - 1);
        var key = new TileKey(zoom, (int)tx, (int)ty);
        TerrainTile? tile;
        if (hint is TerrainTile last && last.Key == key)
            tile = last;
        else if (tiles.TryGetValue(key, out tile))
            hint = tile;
        else
            return false;

        int lx = (int)(ix - tx * size), ly = (int)(iy - ty * size);
        if (lx >= 0 && ly >= 0 && lx + 1 < tile.Size && ly + 1 < tile.Size)
        {
            int i00 = ly * tile.Size + lx, i10 = i00 + 1, i01 = i00 + tile.Size, i11 = i01 + 1;
            sample.Elevation = (float)Bilinear(tile.Heights[i00], tile.Heights[i10], tile.Heights[i01], tile.Heights[i11], fx, fy);
            sample.Shade = (float)Bilinear(tile.Shade[i00], tile.Shade[i10], tile.Shade[i01], tile.Shade[i11], fx, fy) / 255f;
            sample.Slope = (float)Bilinear(tile.Slope[i00], tile.Slope[i10], tile.Slope[i01], tile.Slope[i11], fx, fy);
            return true;
        }

        // tile edge: neighbours from adjacent tiles, or clamped to this tile when they are not loaded
        var p00 = Pixel(tile, zoom, ix, iy);
        var p10 = Pixel(tile, zoom, ix + 1, iy);
        var p01 = Pixel(tile, zoom, ix, iy + 1);
        var p11 = Pixel(tile, zoom, ix + 1, iy + 1);
        sample.Elevation = (float)Bilinear(p00.h, p10.h, p01.h, p11.h, fx, fy);
        sample.Shade = (float)Bilinear(p00.s, p10.s, p01.s, p11.s, fx, fy) / 255f;
        sample.Slope = (float)Bilinear(p00.sl, p10.sl, p01.sl, p11.sl, fx, fy);
        return true;
    }

    private (float h, float s, float sl) Pixel(TerrainTile fallback, int zoom, long gx, long gy)
    {
        const int size = PanoramaLod.TerrainTileSize;
        long world = 1L << zoom;
        gx = ((gx % (world * size)) + world * size) % (world * size); // wraps across the antimeridian
        gy = Math.Clamp(gy, 0, world * size - 1);
        var key = new TileKey(zoom, (int)(gx / size), (int)(gy / size));
        TerrainTile tile = tiles.TryGetValue(key, out var t) ? t : fallback;
        int lx = (int)Math.Clamp(gx - (long)tile.Key.X * size, 0, tile.Size - 1);
        int ly = (int)Math.Clamp(gy - (long)tile.Key.Y * size, 0, tile.Size - 1);
        int i = ly * tile.Size + lx;
        return (tile.Heights[i], tile.Shade[i], tile.Slope[i]);
    }

    private static double Bilinear(double v00, double v10, double v01, double v11, double fx, double fy)
        => (v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy;
}

/// <summary>A decoded imagery tile, RGB row major.</summary>
public sealed class ImageryTile(TileKey key, byte[] rgb, int size)
{
    public TileKey Key { get; } = key;
    public int Size { get; } = size;
    public byte[] Rgb { get; } = rgb;
    public long SizeBytes => Rgb.Length;
}

/// <summary>
/// Imagery of one panorama, from the tile at the requested zoom: nearest pixel, or bilinear (smoother where the
/// imagery is magnified: the foreground, coarsened views). Bilinear sampling clamps at tile edges.
/// </summary>
public sealed class ImageryTileSet(IReadOnlyDictionary<TileKey, ImageryTile> tiles, int tileSize, bool bilinear = false)
{
    public int Count => tiles.Count;

    public bool TrySample(double u, double v, int zoom, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        long world = 1L << zoom;
        double px = u * world * tileSize, py = v * world * tileSize;
        long gx = (long)px, gy = (long)py;
        var key = new TileKey(zoom, (int)Math.Clamp(gx / tileSize, 0, world - 1), (int)Math.Clamp(gy / tileSize, 0, world - 1));
        if (!tiles.TryGetValue(key, out var tile))
            return false;

        // position in the tile's own pixels (a provider may serve tiles larger than its nominal size)
        double scale = (double)tile.Size / tileSize;
        double lxf = (px - (double)key.X * tileSize) * scale, lyf = (py - (double)key.Y * tileSize) * scale;
        var rgb = tile.Rgb;
        if (!bilinear)
        {
            int lx = Math.Clamp((int)lxf, 0, tile.Size - 1), ly = Math.Clamp((int)lyf, 0, tile.Size - 1);
            int i = (ly * tile.Size + lx) * 3;
            r = rgb[i];
            g = rgb[i + 1];
            b = rgb[i + 2];
            return true;
        }

        // pixel centres at +0.5
        double fxy = lxf - 0.5, fyy = lyf - 0.5;
        int x0 = (int)Math.Floor(fxy), y0 = (int)Math.Floor(fyy);
        double fx = fxy - x0, fy = fyy - y0;
        int max = tile.Size - 1;
        int xa = Math.Clamp(x0, 0, max), xb = Math.Clamp(x0 + 1, 0, max);
        int ya = Math.Clamp(y0, 0, max), yb = Math.Clamp(y0 + 1, 0, max);
        int i00 = (ya * tile.Size + xa) * 3, i10 = (ya * tile.Size + xb) * 3, i01 = (yb * tile.Size + xa) * 3, i11 = (yb * tile.Size + xb) * 3;
        double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
        r = (byte)(rgb[i00] * w00 + rgb[i10] * w10 + rgb[i01] * w01 + rgb[i11] * w11 + 0.5);
        g = (byte)(rgb[i00 + 1] * w00 + rgb[i10 + 1] * w10 + rgb[i01 + 1] * w01 + rgb[i11 + 1] * w11 + 0.5);
        b = (byte)(rgb[i00 + 2] * w00 + rgb[i10 + 2] * w10 + rgb[i01 + 2] * w01 + rgb[i11 + 2] * w11 + 0.5);
        return true;
    }
}

/// <summary>Tiles crossed by the rays of a panorama.</summary>
public static class PanoramaTileEnumerator
{
    /// <summary>
    /// Tiles covering the view sector, band by band (one zoom per distance band). The sector is sampled on a polar
    /// grid finer than a quarter tile, and each sample also adds the tiles within a quarter tile of it, so no ray
    /// crosses a tile that is not listed.
    /// </summary>
    public static HashSet<TileKey> Tiles(PanoramaRequest request, double[] distances, int[] zooms, int tileSize)
    {
        var keys = new HashSet<TileKey>();
        double lat0 = request.Latitude, lon0 = request.Longitude;
        double azStart = request.Azimuth - request.Fov / 2, azEnd = request.Azimuth + request.Fov / 2;

        foreach (var (zoom, start, end) in PanoramaLod.Bands(distances, zooms))
        {
            double groundTile = PanoramaGeometry.GroundPixelSize(zoom, tileSize, lat0) * tileSize;
            double step = groundTile / 4;
            double azStep = Math.Min(request.Fov, step / Math.Max(end, step) * PanoramaGeometry.RadToDeg);
            int azCount = (int)Math.Ceiling(request.Fov / azStep);
            int dCount = (int)Math.Ceiling((end - start) / step);
            double marginPixels = tileSize / 4d;

            for (int a = 0; a <= azCount; a++)
            {
                double az = Math.Min(azEnd, azStart + a * azStep);
                for (int k = 0; k <= dCount; k++)
                {
                    double d = Math.Min(end, start + k * step);
                    var (lat, lon) = PanoramaGeometry.Destination(lat0, lon0, az, d);
                    var (px, py) = PanoramaGeometry.ToGlobalPixel(lat, lon, zoom, tileSize);
                    Add(keys, zoom, px, py, tileSize);
                    Add(keys, zoom, px - marginPixels, py - marginPixels, tileSize);
                    Add(keys, zoom, px + marginPixels, py - marginPixels, tileSize);
                    Add(keys, zoom, px - marginPixels, py + marginPixels, tileSize);
                    Add(keys, zoom, px + marginPixels, py + marginPixels, tileSize);
                }
            }
        }
        return keys;
    }

    internal static void Add(HashSet<TileKey> keys, int zoom, double px, double py, int tileSize)
    {
        long world = 1L << zoom;
        long tx = (long)Math.Floor(px / tileSize), ty = (long)Math.Floor(py / tileSize);
        tx = ((tx % world) + world) % world;
        if (ty < 0 || ty >= world) return;
        keys.Add(new TileKey(zoom, (int)tx, (int)ty));
    }
}
