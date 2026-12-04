using System;

namespace DEM.Net.Core.Panorama;

/// <summary>
/// Web Mercator terrain tiles read from a single geographic GeoTIFF (GEBCO's global grid): the tile's window of the
/// file is read once, then resampled, bilinear where the tile is finer than the file, averaged over the covered cells
/// where it is coarser. No tile is written to disk.
/// </summary>
public static class PanoramaBathymetry
{
    /// <summary>Heights of tile <paramref name="key"/>, <paramref name="size"/>² row major, meters (no data: 0).</summary>
    /// <param name="filePath">The GeoTIFF, in geographic coordinates (EPSG:4326)</param>
    public static float[] ReadTile(string filePath, DEMFileDefinition format, TileKey key, int size)
    {
        using var tiff = new GeoTiff(filePath);
        var metadata = tiff.ParseMetaData(format);
        return ReadTile(tiff, metadata, key, size);
    }

    internal static float[] ReadTile(IRasterFile file, FileMetadata metadata, TileKey key, int size)
    {
        // pixel (x, y) is centred at (west + (x + 0.5) dx, north - (y + 0.5) dy)
        double west = metadata.PhysicalStartLon, north = metadata.PhysicalEndLat;
        double dx = Math.Abs(metadata.pixelSizeX), dy = Math.Abs(metadata.pixelSizeY);
        if (metadata.FileFormat.Registration == DEMFileRegistrationMode.Grid)
        {
            west = metadata.DataStartLon - dx / 2;
            north = metadata.DataEndLat + dy / 2;
        }
        int width = metadata.Width, height = metadata.Height;
        float noData = metadata.NoDataValueFloat;

        double world = (double)(1L << key.Z) * size;
        double lonW = key.X * size / world * 360 - 180, lonE = (key.X + 1) * size / world * 360 - 180;
        double latN = MercatorLatitude(key.Y * size / world), latS = MercatorLatitude((key.Y + 1) * size / world);

        // window of the file around the tile (one more pixel each side for the interpolation)
        int x0 = Math.Clamp((int)Math.Floor((lonW - west) / dx - 0.5) - 1, 0, width - 1);
        int x1 = Math.Clamp((int)Math.Ceiling((lonE - west) / dx - 0.5) + 1, 0, width - 1);
        int y0 = Math.Clamp((int)Math.Floor((north - latN) / dy - 0.5) - 1, 0, height - 1);
        int y1 = Math.Clamp((int)Math.Ceiling((north - latS) / dy - 0.5) + 1, 0, height - 1);
        int ww = x1 - x0 + 1, wh = y1 - y0 + 1;
        var window = new float[ww * wh];
        for (int y = 0; y < wh; y++)
        {
            for (int x = 0; x < ww; x++)
            {
                float h = file.GetElevationAtPoint(metadata, x0 + x, y0 + y);
                window[y * ww + x] = h == noData || h < -12000 || h > 9000 ? 0 : h;
            }
        }

        var heights = new float[size * size];
        double pixelLon = 360 / world;
        double footprintX = pixelLon / dx; // tile pixel width, in file pixels
        for (int r = 0; r < size; r++)
        {
            double lat = MercatorLatitude((key.Y * size + r + 0.5) / world);
            double footprintY = (MercatorLatitude((key.Y * size + r) / world) - MercatorLatitude((key.Y * size + r + 1) / world)) / dy;
            double sy = (north - lat) / dy - 0.5 - y0;
            for (int c = 0; c < size; c++)
            {
                double lon = lonW + (c + 0.5) * pixelLon;
                double sx = (lon - west) / dx - 0.5 - x0;
                heights[r * size + c] = footprintX <= 1.5 && footprintY <= 1.5
                    ? Bilinear(window, ww, wh, sx, sy)
                    : Average(window, ww, wh, sx, sy, footprintX, footprintY);
            }
        }
        return heights;
    }

    /// <summary>Latitude of a normalized Web Mercator v (0 at the north edge, 1 at the south edge), degrees.</summary>
    private static double MercatorLatitude(double v) => Math.Atan(Math.Sinh(Math.PI * (1 - 2 * v))) * PanoramaGeometry.RadToDeg;

    private static float Bilinear(float[] window, int ww, int wh, double sx, double sy)
    {
        sx = Math.Clamp(sx, 0, ww - 1);
        sy = Math.Clamp(sy, 0, wh - 1);
        int ix = Math.Min((int)sx, Math.Max(0, ww - 2)), iy = Math.Min((int)sy, Math.Max(0, wh - 2));
        int ix1 = Math.Min(ix + 1, ww - 1), iy1 = Math.Min(iy + 1, wh - 1);
        double fx = sx - ix, fy = sy - iy;
        double top = window[iy * ww + ix] * (1 - fx) + window[iy * ww + ix1] * fx;
        double bottom = window[iy1 * ww + ix] * (1 - fx) + window[iy1 * ww + ix1] * fx;
        return (float)(top * (1 - fy) + bottom * fy);
    }

    /// <summary>Mean of the file cells whose centre is inside the tile pixel.</summary>
    private static float Average(float[] window, int ww, int wh, double sx, double sy, double fx, double fy)
    {
        int xa = Math.Clamp((int)Math.Ceiling(sx - fx / 2), 0, ww - 1), xb = Math.Clamp((int)Math.Floor(sx + fx / 2), 0, ww - 1);
        int ya = Math.Clamp((int)Math.Ceiling(sy - fy / 2), 0, wh - 1), yb = Math.Clamp((int)Math.Floor(sy + fy / 2), 0, wh - 1);
        if (xb < xa || yb < ya) return Bilinear(window, ww, wh, sx, sy);
        double sum = 0;
        for (int y = ya; y <= yb; y++)
            for (int x = xa; x <= xb; x++)
                sum += window[y * ww + x];
        return (float)(sum / ((xb - xa + 1) * (yb - ya + 1)));
    }
}
