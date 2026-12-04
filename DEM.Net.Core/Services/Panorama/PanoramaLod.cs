using System;
using System.Collections.Generic;

namespace DEM.Net.Core.Panorama;

/// <summary>
/// Where the rays are sampled and at which zoom: steps and terrain pixels grow with the distance, so that a step
/// and a terrain pixel stay about one image pixel wide. Shared by the tile loader (which tiles to fetch) and the
/// renderer (which tile each sample reads).
/// </summary>
public sealed class PanoramaLod
{
    /// <summary>Mapterhorn tiles.</summary>
    public const int TerrainTileSize = 512;
    public const int TerrainMinZoom = DEMDataSet.MapterhornMinZoom;
    /// <summary>Finer zooms only matter within a few hundred meters, where the ground is mostly out of frame.</summary>
    public const int TerrainMaxZoom = 13;

    /// <summary>
    /// Bathymetry tiles (<see cref="PanoramaRequest.BathymetryDataSet"/>, same tile size). z7 is 611 m per pixel at the
    /// equator, 430 m at 45°: about GEBCO's 15″ (464 m), a finer zoom would only interpolate.
    /// </summary>
    public const int BathymetryMinZoom = 5, BathymetryMaxZoom = 7;

    /// <summary>First sample, meters from the viewpoint.</summary>
    public const double StartDistance = 5;

    /// <summary>Terrain zooms used by this view.</summary>
    public int MinZoom { get; }
    public int MaxZoom { get; }

    public double[] Distances { get; }
    public int[] TerrainZooms { get; }

    /// <summary>Imagery zoom per distance, null for the shaded relief.</summary>
    public int[]? ImageryZooms { get; }
    public int ImageryTileSize { get; }

    public double DegreesPerPixel { get; }

    /// <summary>
    /// Within this distance a high quality render keeps its imagery detail when the view needs too many tiles, meters:
    /// the foreground is where the imagery is seen closest.
    /// </summary>
    public const double HighQualityNearField = 3000;

    public PanoramaLod(PanoramaRequest request)
    {
        bool bathymetry = request.BathymetryDataSet != null;
        MinZoom = bathymetry ? BathymetryMinZoom : TerrainMinZoom;
        MaxZoom = bathymetry ? BathymetryMaxZoom : TerrainMaxZoom;
        int width = request.RenderWidth;
        DegreesPerPixel = request.Fov / width;
        double radPerPx = DegreesPerPixel * PanoramaGeometry.DegToRad;
        double coarse = request.Draft ? 2 : 1;

        double stepRatio = Math.Clamp(radPerPx * coarse, 0.0006 / request.PixelScale, 0.006);
        double minStep = 2 * coarse;
        // a high quality render keeps the terrain of a standard one: four times the tiles otherwise, for ridges that
        // bilinear sampling already draws smooth
        double terrainRatio = radPerPx * request.PixelScale * 1.5 * coarse;
        double lat = request.Latitude;
        double maxDistance = request.MaxDistanceKm * 1000d;

        var distances = new List<double>(4096);
        for (double d = StartDistance; d <= maxDistance; d += Math.Max(minStep, d * stepRatio))
            distances.Add(d);
        Distances = [.. distances];

        TerrainZooms = new int[Distances.Length];
        for (int i = 0; i < Distances.Length; i++)
            TerrainZooms[i] = TerrainZoom(Distances[i], terrainRatio, lat);

        if (request.Imagery is { } provider)
        {
            ImageryTileSize = provider.TileSize;
            double quality = request.ImageryQuality switch { 1 => 2.0, 3 => 0.7, _ => 1.2 };
            double imageryRatio = radPerPx * quality * coarse;
            // the foreground: finest pixel and zoom
            double minPixel = request.HighQuality ? 0.25 : 0.5;
            int maxZoom = Math.Min(provider.MaxZoom, request.HighQuality ? 19 : 18);
            ImageryZooms = new int[Distances.Length];
            for (int i = 0; i < Distances.Length; i++)
            {
                double pixel = Math.Max(minPixel, Distances[i] * imageryRatio);
                ImageryZooms[i] = PanoramaGeometry.ZoomForPixelSize(pixel, lat, provider.TileSize, 1, maxZoom);
            }
        }
    }

    /// <summary>One zoom level less imagery detail beyond <paramref name="fromDistance"/> (when a view needs too many tiles).</summary>
    public void CoarsenImagery(double fromDistance = 0)
    {
        if (ImageryZooms == null) return;
        for (int i = 0; i < ImageryZooms.Length; i++)
        {
            if (Distances[i] >= fromDistance)
                ImageryZooms[i] = Math.Max(1, ImageryZooms[i] - 1);
        }
    }

    private int TerrainZoom(double distance, double ratio, double lat)
        => PanoramaGeometry.ZoomForPixelSize(Math.Max(4, distance * ratio), lat, TerrainTileSize, MinZoom, MaxZoom);

    /// <summary>Terrain zoom at a distance (for points off the sampled rays, e.g. summits).</summary>
    public int TerrainZoomAt(double distance)
    {
        int i = Array.BinarySearch(Distances, distance);
        if (i < 0) i = Math.Min(Distances.Length - 1, Math.Max(0, ~i - 1));
        return TerrainZooms[i];
    }

    /// <summary>Distance ranges [start, end] sampled at each zoom.</summary>
    public static IEnumerable<(int zoom, double start, double end)> Bands(double[] distances, int[] zooms)
    {
        int i = 0;
        while (i < distances.Length)
        {
            int j = i;
            while (j + 1 < distances.Length && zooms[j + 1] == zooms[i]) j++;
            yield return (zooms[i], distances[i], distances[j]);
            i = j + 1;
        }
    }
}
