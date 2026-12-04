using System;
using System.Collections.Generic;

namespace DEM.Net.Core.Panorama;

/// <summary>
/// A panorama as seen from a viewpoint: cylindrical projection centred on <see cref="Azimuth"/>, the same angular
/// scale horizontally and vertically.
/// </summary>
public sealed class PanoramaRequest
{
    public const double MinFov = 10, MaxFov = 360;
    public const double DistanceMinKm = 5, DistanceMaxKm = 200;
    public const double MaxObserverHeight = 500;
    public const int MinWidth = 400, MaxWidth = 4000;
    /// <summary>Width of a draft render, whatever <see cref="Width"/> is.</summary>
    public const int MaxDraftWidth = 1000;
    /// <summary>A high quality render has this many times the pixels of <see cref="Width"/>, in each direction.</summary>
    public const int HighQualityScale = 2;

    public double Latitude { get; init; }
    public double Longitude { get; init; }

    /// <summary>Eye height above the ground, in meters.</summary>
    public double ObserverHeight { get; init; } = 2;

    /// <summary>Azimuth of the image centre, degrees clockwise from north.</summary>
    public double Azimuth { get; init; }

    /// <summary>Horizontal field of view, degrees.</summary>
    public double Fov { get; init; } = 90;

    public double MaxDistanceKm { get; init; } = 100;

    /// <summary>Image width in pixels.</summary>
    public int Width { get; init; } = 1600;

    /// <summary>Faster, coarser render (smaller image, longer steps, coarser terrain), for interactive changes.</summary>
    public bool Draft { get; init; }

    /// <summary>
    /// Slower, finer render: the same frame at <see cref="HighQualityScale"/> times the resolution (the result is
    /// <see cref="RenderWidth"/> wide), finer imagery near the observer, filtered imagery. Not with <see cref="Draft"/>.
    /// </summary>
    public bool HighQuality { get; init; }

    /// <summary>Terrain colours from imagery tiles instead of the shaded relief palette.</summary>
    public bool Textured => Imagery != null;

    /// <summary>Imagery provider, null for the shaded relief.</summary>
    public Imagery.ImageryProvider? Imagery { get; init; }

    /// <summary>Imagery detail: 1 = coarse, 2 = medium, 3 = fine.</summary>
    public int ImageryQuality { get; init; } = 2;

    /// <summary>
    /// Ridge lines, drawn where a surface hides farther terrain or the sky: how dark they are, 0 (none) to 1 (black),
    /// for the nearest terrain; they fade with the haze.
    /// </summary>
    public double RidgeLineStrength { get; init; } = 0.5;

    /// <summary>
    /// 0 to 1: how small a jump in distance across an edge still draws a ridge line. Higher also outlines the spurs and
    /// ridges in front of their own slopes, a few hundred meters behind them; lower keeps the main ridges only.
    /// </summary>
    public double RidgeLineSensitivity { get; init; } = 0.5;

    /// <summary>
    /// The frame reaches down to the lowest terrain in sight, such as a valley floor below the viewpoint (the image may
    /// then be up to 1.5 times as tall as wide). False: a compact strip, a little foreground below the skyline.
    /// </summary>
    public bool FullVerticalExtent { get; init; } = true;

    /// <summary>Atmospheric refraction coefficient (0.13: standard atmosphere).</summary>
    public double Refraction { get; init; } = 0.13;

    public const double BuildingsDistanceMinKm = 0.5, BuildingsDistanceMaxKm = 15;

    /// <summary>
    /// Draws the 3D buildings given to <see cref="PanoramaService.RenderAsync"/>, out to
    /// <see cref="BuildingsMaxDistanceKm"/>.
    /// </summary>
    public bool Buildings { get; init; }

    /// <summary>How far buildings are drawn, km (and no farther than <see cref="MaxDistanceKm"/>).</summary>
    public double BuildingsMaxDistanceKm { get; init; } = 5;

    /// <summary>Distance within which buildings are drawn, meters.</summary>
    public double BuildingsMaxDistance => Math.Min(BuildingsMaxDistanceKm, MaxDistanceKm) * 1000d;

    public const double MaxVerticalExaggeration = 20;

    /// <summary>
    /// Null: Mapterhorn terrain, the sea drawn flat at 0 m. A single GeoTIFF dataset with bathymetry
    /// (<see cref="DEMDataSet.GEBCO_2026"/>): its terrain, sea floor included; <see cref="ObserverHeight"/> is then
    /// above the sea floor. No imagery nor buildings, and the summits and places are not placed.
    /// </summary>
    public DEMDataSet? BathymetryDataSet { get; init; }

    /// <summary>Elevations are multiplied by this (from 0 m: the sea level stays), with <see cref="BathymetryDataSet"/> only.</summary>
    public double VerticalExaggeration { get; init; } = 1;

    /// <summary>
    /// With <see cref="BathymetryDataSet"/>: opacity of the sea, 0 (none: the sea floor seen through air) to 1. Terrain
    /// below 0 m is tinted by the length of water the line of sight crosses; from under the surface, the surface replaces
    /// the sky.
    /// </summary>
    public double SeaOpacity { get; init; }

    /// <summary>Returns an error message, or null when the request is valid.</summary>
    public string? Validate()
    {
        if (!double.IsFinite(Latitude) || Math.Abs(Latitude) > 84) return "Latitude must be between -84 and 84.";
        if (!double.IsFinite(Longitude) || Math.Abs(Longitude) > 180) return "Longitude must be between -180 and 180.";
        if (!double.IsFinite(Azimuth)) return "Azimuth is invalid.";
        if (!(Fov >= MinFov && Fov <= MaxFov)) return $"Field of view must be between {MinFov} and {MaxFov} degrees.";
        if (!(MaxDistanceKm >= DistanceMinKm && MaxDistanceKm <= DistanceMaxKm)) return $"Distance must be between {DistanceMinKm} and {DistanceMaxKm} km.";
        if (!(ObserverHeight >= 0 && ObserverHeight <= MaxObserverHeight)) return $"Observer height must be between 0 and {MaxObserverHeight} m.";
        if (Width < MinWidth || Width > MaxWidth) return $"Width must be between {MinWidth} and {MaxWidth} pixels.";
        if (ImageryQuality < 1 || ImageryQuality > 3) return "Imagery quality must be 1, 2 or 3.";
        if (Draft && HighQuality) return "A render cannot be both draft and high quality.";
        if (!(RidgeLineStrength >= 0 && RidgeLineStrength <= 1)) return "Ridge line strength must be between 0 and 1.";
        if (!(RidgeLineSensitivity >= 0 && RidgeLineSensitivity <= 1)) return "Ridge line sensitivity must be between 0 and 1.";
        if (!(BuildingsMaxDistanceKm >= BuildingsDistanceMinKm && BuildingsMaxDistanceKm <= BuildingsDistanceMaxKm))
            return $"Buildings distance must be between {BuildingsDistanceMinKm} and {BuildingsDistanceMaxKm} km.";
        if (!(VerticalExaggeration >= 1 && VerticalExaggeration <= MaxVerticalExaggeration))
            return $"Vertical exaggeration must be between 1 and {MaxVerticalExaggeration}.";
        if (!(SeaOpacity >= 0 && SeaOpacity <= 1)) return "Sea opacity must be between 0 and 1.";
        if (BathymetryDataSet == null)
        {
            if (VerticalExaggeration != 1) return "Vertical exaggeration needs a dataset with bathymetry.";
        }
        else
        {
            if (BathymetryDataSet.FileFormat.Type != DEMFileType.GEOTIFF) return "The bathymetry dataset must be a GeoTIFF.";
            if (Imagery != null) return "Imagery is not available with bathymetry.";
            if (Buildings) return "Buildings are not available with bathymetry.";
        }
        return null;
    }

    /// <summary>Width actually rendered.</summary>
    public int RenderWidth => Draft ? Math.Min(Width, MaxDraftWidth) : HighQuality ? Width * HighQualityScale : Width;

    /// <summary>Image pixels per pixel of a standard render of the same frame.</summary>
    internal int PixelScale => HighQuality ? HighQualityScale : 1;
}

/// <summary>A summit, or a named place, to place on the panorama.</summary>
/// <param name="Elevation">From the source data; the terrain's when null (places usually have none)</param>
/// <param name="Kind">What it is, as the caller names it ("peak", "volcano", "city", "town"); carried to <see cref="PanoramaPeak.Kind"/></param>
/// <param name="Population">For places, when known</param>
public readonly record struct PeakCandidate(string Name, double Latitude, double Longitude, float? Elevation, string? Kind = null, long? Population = null);

/// <summary>
/// A building to draw: a triangle mesh in geographic coordinates, its heights measured from its own ground. The
/// renderer seats it on the panorama terrain, at the lowest terrain under its vertices (walls reaching the ground
/// then stay in contact with it on a slope, buried uphill).
/// </summary>
public sealed class PanoramaBuilding
{
    /// <summary>Vertex latitudes, degrees.</summary>
    public double[] Latitudes { get; init; } = [];

    /// <summary>Vertex longitudes, degrees.</summary>
    public double[] Longitudes { get; init; } = [];

    /// <summary>Vertex heights above the building's ground, meters.</summary>
    public float[] Heights { get; init; } = [];

    /// <summary>Triangles, three vertex indices each.</summary>
    public int[] Indices { get; init; } = [];

    /// <summary>
    /// Vertex colours, 0xRRGGBB; a triangle takes its first vertex's colour. Null for the default colours: light
    /// walls, grey flat roofs, tiled pitched roofs.
    /// </summary>
    public uint[]? Colors { get; init; }
}

/// <summary>A summit, or a named place, inside the panorama frame.</summary>
public sealed class PanoramaPeak
{
    public string Name { get; init; } = null!;

    /// <summary><see cref="PeakCandidate.Kind"/>.</summary>
    public string? Kind { get; init; }

    /// <summary><see cref="PeakCandidate.Population"/>.</summary>
    public long? Population { get; init; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }

    /// <summary>Elevation from the peak data, or from the terrain when it has none.</summary>
    public float Elevation { get; init; }

    /// <summary>Distance from the viewpoint, meters.</summary>
    public double Distance { get; init; }

    /// <summary>Azimuth from the viewpoint, degrees clockwise from north [0, 360).</summary>
    public double Azimuth { get; init; }

    /// <summary>Apparent elevation angle above the eye's horizontal plane (curvature and refraction included), degrees.</summary>
    public double ElevationAngle { get; init; }

    /// <summary>Position of the summit in the image, pixels.</summary>
    public double X { get; init; }
    public double Y { get; init; }

    /// <summary>True when no nearer terrain hides the summit.</summary>
    public bool Visible { get; init; }
}

/// <summary>Maps image pixels to view directions.</summary>
public sealed class PanoramaProjection
{
    /// <summary>Azimuth of the left image edge, degrees (may be negative or above 360).</summary>
    public double AzimuthStart { get; init; }

    /// <summary>Degrees per pixel, horizontally and vertically.</summary>
    public double DegreesPerPixel { get; init; }

    /// <summary>Elevation angle of the top image edge, degrees.</summary>
    public double AngleTop { get; init; }

    public int Width { get; init; }
    public int Height { get; init; }

    public double AzimuthAt(double x) => AzimuthStart + x * DegreesPerPixel;
    public double AngleAt(double y) => AngleTop - y * DegreesPerPixel;

    /// <summary>Pixel column of an azimuth, or NaN when outside the frame.</summary>
    public double XOf(double azimuth)
    {
        double x = PanoramaGeometry.NormalizeDegrees(azimuth - AzimuthStart) / DegreesPerPixel;
        return x <= Width ? x : double.NaN;
    }

    public double YOf(double angle) => (AngleTop - angle) / DegreesPerPixel;
}

public sealed class PanoramaResult
{
    /// <summary>Encoded image (WebP).</summary>
    public byte[] Image { get; init; } = null!;
    public string ImageMimeType { get; init; } = "image/webp";

    public PanoramaProjection Projection { get; init; } = null!;

    /// <summary>Ground elevation at the viewpoint, meters.</summary>
    public float GroundElevation { get; init; }

    /// <summary>Elevation of the eye: ground plus observer height, meters.</summary>
    public float EyeElevation { get; init; }

    /// <summary>Per column: elevation angle of the skyline, degrees (NaN when the column shows no terrain).</summary>
    public float[] SkylineAngles { get; init; } = [];

    /// <summary>Per column: distance of the skyline, meters (NaN when the column shows no terrain).</summary>
    public float[] SkylineDistances { get; init; } = [];

    /// <summary>Summits in the frame, visible or hidden.</summary>
    public List<PanoramaPeak> Peaks { get; init; } = [];

    public PanoramaTimings Timings { get; init; } = new();
}

public sealed class PanoramaTimings
{
    public long TilesMs { get; set; }
    public long RenderMs { get; set; }
    /// <summary>Waiting for the summits (fetched while the tiles load) and placing them; the image is encoded meanwhile.</summary>
    public long PeaksMs { get; set; }
    public long EncodeMs { get; set; }
    public int TerrainTiles { get; set; }
    public int ImageryTiles { get; set; }

    /// <summary>Finding the buildings (alongside the tiles).</summary>
    public long BuildingsFetchMs { get; set; }
    /// <summary>Drawing the buildings (part of <see cref="RenderMs"/>).</summary>
    public long BuildingsMs { get; set; }
    /// <summary>Buildings drawn (at least partly in the frame and large enough).</summary>
    public int Buildings { get; set; }

    public override string ToString() => $"tiles {TilesMs} ms ({TerrainTiles} terrain, {ImageryTiles} imagery), render {RenderMs} ms, peaks {PeaksMs} ms, encode {EncodeMs} ms (alongside)"
        + (Buildings > 0 || BuildingsFetchMs > 0 ? $", buildings found in {BuildingsFetchMs} ms, {Buildings} drawn in {BuildingsMs} ms" : "");
}
