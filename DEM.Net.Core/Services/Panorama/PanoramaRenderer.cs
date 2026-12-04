using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DEM.Net.Core.Panorama;

/// <summary>Terrain at a point: elevation, hillshade and slope.</summary>
public struct TerrainSample
{
    public float Elevation;
    /// <summary>Lambert lighting from the sun, 0 (facing away) to 1 (facing the sun).</summary>
    public float Shade;
    /// <summary>Slope, degrees.</summary>
    public float Slope;
}

/// <summary>
/// Terrain lookup. Points are in normalized Web Mercator world coordinates: u = 0 at 180°W, 1 at 180°E; v = 0 at
/// the north edge of the Mercator square, 1 at its south edge.
/// </summary>
public interface IPanoramaTerrain
{
    bool TrySample(double u, double v, int zoom, out TerrainSample sample);

    /// <summary>
    /// Same, for successive points of one ray: <paramref name="hint"/> starts null and the implementation may keep
    /// whatever speeds up the next lookup in it (the last tile).
    /// </summary>
    bool TrySample(double u, double v, int zoom, ref object? hint, out TerrainSample sample) => TrySample(u, v, zoom, out sample);
}

/// <summary>
/// Floating horizon renderer. Each image column is one azimuth: the ray is marched outward and a sample is drawn
/// when it rises above everything nearer, filling the rows between the previous horizon and its own elevation
/// angle. A depth buffer (distance per pixel) gives the ridge lines and the summit visibility tests.
/// </summary>
public sealed partial class PanoramaRenderer
{
    // Colours
    private static readonly Rgb SkyHorizon = new(216, 228, 240);
    private static readonly Rgb SkyZenith = new(104, 152, 210);
    private static readonly Rgb Haze = new(198, 211, 226);
    private static readonly Rgb Water = new(70, 104, 134);

    // Sea floor view (bathymetry)
    /// <summary>Colour of the sea the line of sight crosses.</summary>
    private static readonly Rgb SeaWater = new(28, 84, 120);
    /// <summary>The surface seen from below, before the water in front of it.</summary>
    private static readonly Rgb SeaSurface = new(120, 176, 205);
    /// <summary>Length of water that hides 63 % of the terrain colour at full sea opacity, meters (real, not exaggerated).</summary>
    private const double SeaClarity = 30000;
    /// <summary>Share of the sea opacity any terrain seen through water gets, however near: the surface crossed from above, or being in the water.</summary>
    private const double SurfaceOpacity = 0.35;

    /// <summary>Distance at which haze covers 63 % of the terrain colour, meters.</summary>
    private const double HazeDistance = 55000;
    private const double MaxHaze = 0.88;

    private readonly PanoramaRequest _request;
    private readonly PanoramaLod _lod;
    private readonly IPanoramaTerrain _terrain;
    private readonly ImageryTileSet? _imagery;
    private readonly float _eye;

    /// <summary>Terrain from a bathymetry dataset: nothing is clamped at 0 m, sea floor colours, the sea plane.</summary>
    private readonly bool _bathymetry;
    private readonly double _exaggeration;
    private readonly double _sea;
    /// <summary>Curvature drop per squared meter: drop(d) = _dropPerM2 · d².</summary>
    private readonly double _dropPerM2;

    private readonly int _width;
    private readonly double _degPerPx;
    private readonly double _azimuthStart;
    private readonly double _sinLat0, _cosLat0, _lon0;
    private readonly double[] _sinD, _cosD, _drop;
    private readonly double[] _sinAz, _cosAz;

    public PanoramaRenderer(PanoramaRequest request, PanoramaLod lod, IPanoramaTerrain terrain, ImageryTileSet? imagery, float eyeElevation)
    {
        _request = request;
        _lod = lod;
        _terrain = terrain;
        _imagery = imagery;
        _eye = eyeElevation;
        _bathymetry = request.BathymetryDataSet != null;
        _exaggeration = _bathymetry ? request.VerticalExaggeration : 1;
        _sea = _bathymetry ? request.SeaOpacity : 0;
        _dropPerM2 = PanoramaGeometry.CurvatureDrop(1, request.Refraction);

        _width = request.RenderWidth;
        _degPerPx = lod.DegreesPerPixel;
        _azimuthStart = request.Azimuth - request.Fov / 2d;

        double lat0 = request.Latitude * PanoramaGeometry.DegToRad;
        _sinLat0 = Math.Sin(lat0);
        _cosLat0 = Math.Cos(lat0);
        _lon0 = request.Longitude * PanoramaGeometry.DegToRad;

        var d = lod.Distances;
        _sinD = new double[d.Length];
        _cosD = new double[d.Length];
        _drop = new double[d.Length];
        for (int i = 0; i < d.Length; i++)
        {
            double δ = d[i] / PanoramaGeometry.EarthRadius;
            _sinD[i] = Math.Sin(δ);
            _cosD[i] = Math.Cos(δ);
            _drop[i] = PanoramaGeometry.CurvatureDrop(d[i], request.Refraction);
        }

        _sinAz = new double[_width];
        _cosAz = new double[_width];
        for (int x = 0; x < _width; x++)
        {
            double θ = (_azimuthStart + (x + 0.5) * _degPerPx) * PanoramaGeometry.DegToRad;
            _sinAz[x] = Math.Sin(θ);
            _cosAz[x] = Math.Cos(θ);
        }
    }

    public sealed class Output
    {
        public PanoramaProjection Projection { get; init; } = null!;
        /// <summary>RGB, row major.</summary>
        public byte[] Pixels { get; init; } = null!;
        /// <summary>Distance per pixel, meters; +∞ for the sky.</summary>
        public float[] Depth { get; init; } = null!;
        /// <summary>
        /// <see cref="Depth"/> of the terrain alone, before the buildings (the same array without them): summits and
        /// places are tested against the terrain, a town is not hidden by its own nearer houses.
        /// </summary>
        public float[] TerrainDepth { get; init; } = null!;
        /// <summary>Buildings drawn.</summary>
        public int Buildings { get; init; }
        /// <summary>Time spent on the buildings, ms.</summary>
        public long BuildingsMs { get; init; }
        public float[] SkylineAngles { get; init; } = null!;
        public float[] SkylineDistances { get; init; } = null!;
    }

    /// <summary>Normalized Web Mercator coordinates of the point at distance index <paramref name="i"/> on column <paramref name="x"/>.</summary>
    internal void PointAt(int x, int i, out double u, out double v)
    {
        double sinLat = _sinLat0 * _cosD[i] + _cosLat0 * _sinD[i] * _cosAz[x];
        double lon = _lon0 + Math.Atan2(_sinAz[x] * _sinD[i] * _cosLat0, _cosD[i] - _sinLat0 * sinLat);
        sinLat = Math.Clamp(sinLat, -0.9999999, 0.9999999);
        u = (lon + Math.PI) / (2 * Math.PI);
        u -= Math.Floor(u);
        v = 0.5 - Math.Log((1 + sinLat) / (1 - sinLat)) / (4 * Math.PI);
    }

    /// <summary>
    /// <see cref="PointAt"/> for every distance of column <paramref name="x"/>, <see cref="Vector{T}.Count"/> points at a
    /// time. The rays never reach a pole (latitude ≤ 84°, distance ≤ 200 km), so the denominator of the longitude's
    /// atan2 stays positive and atan(y / x) gives the same angle.
    /// </summary>
    internal void ColumnPoints(int x, Span<double> us, Span<double> vs)
    {
        int n = _sinD.Length;
        int i = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<double>.Count)
        {
            var sinD = MemoryMarshal.Cast<double, Vector<double>>(_sinD.AsSpan());
            var cosD = MemoryMarshal.Cast<double, Vector<double>>(_cosD.AsSpan());
            var uOut = MemoryMarshal.Cast<double, Vector<double>>(us);
            var vOut = MemoryMarshal.Cast<double, Vector<double>>(vs);

            var sinLat0 = new Vector<double>(_sinLat0);
            var b = new Vector<double>(_cosLat0 * _cosAz[x]);
            var c = new Vector<double>(_sinAz[x] * _cosLat0);
            var lon0 = new Vector<double>(_lon0 + Math.PI);
            var invTwoPi = new Vector<double>(1 / (2 * Math.PI));
            var invFourPi = new Vector<double>(1 / (4 * Math.PI));
            var half = new Vector<double>(0.5);
            var one = Vector<double>.One;
            var lo = new Vector<double>(-0.9999999);
            var hi = new Vector<double>(0.9999999);

            for (int k = 0; k < sinD.Length; k++)
            {
                var sinLat = sinLat0 * cosD[k] + b * sinD[k];
                var lon = lon0 + PanoramaVectorMath.Atan(c * sinD[k] / (cosD[k] - sinLat0 * sinLat));
                sinLat = Vector.Min(hi, Vector.Max(lo, sinLat));
                var u = lon * invTwoPi;
                uOut[k] = u - Vector.Floor(u);
                vOut[k] = half - Vector.Log((one + sinLat) / (one - sinLat)) * invFourPi;
            }
            i = sinD.Length * Vector<double>.Count;
        }
        for (; i < n; i++)
            PointAt(x, i, out us[i], out vs[i]);
    }

    public static (double u, double v) ToWorld(double lat, double lon)
    {
        double sinLat = Math.Clamp(Math.Sin(lat * PanoramaGeometry.DegToRad), -0.9999999, 0.9999999);
        double u = (lon + 180d) / 360d;
        u -= Math.Floor(u);
        return (u, 0.5 - Math.Log((1 + sinLat) / (1 - sinLat)) / (4 * Math.PI));
    }

    public Output Render(CancellationToken cancellationToken = default) => Render(null, cancellationToken);

    /// <param name="buildings">3D buildings to draw over the terrain, null for none</param>
    public Output Render(IReadOnlyList<PanoramaBuilding>? buildings, CancellationToken cancellationToken = default)
    {
        var buildingsWatch = System.Diagnostics.Stopwatch.StartNew();
        var prepared = buildings is { Count: > 0 } ? PrepareBuildings(buildings, cancellationToken) : [];
        long prepareMs = buildingsWatch.ElapsedMilliseconds;

        var (angleTop, height) = VerticalRange(BuildingsTopAngle(prepared), cancellationToken);
        var projection = new PanoramaProjection
        {
            AzimuthStart = _azimuthStart,
            DegreesPerPixel = _degPerPx,
            AngleTop = angleTop,
            Width = _width,
            Height = height,
        };

        // tan of each row's elevation angle (pixel centres), compared with the samples' (h - drop - eye) / d
        var rowTan = new double[height];
        for (int y = 0; y < height; y++)
            rowTan[y] = Math.Tan(projection.AngleAt(y + 0.5) * PanoramaGeometry.DegToRad);

        var pixels = new byte[_width * height * 3];
        var depth = new float[_width * height];
        Array.Fill(depth, float.PositiveInfinity);
        var skyAngles = new float[_width];
        var skyDistances = new float[_width];

        var parallel = new ParallelOptions { CancellationToken = cancellationToken };
        int n = _lod.Distances.Length;
        Parallel.For(0, _width, parallel, () => new double[2 * n], (x, _, buffer) =>
        {
            RenderColumn(x, height, rowTan, pixels, depth, skyAngles, skyDistances, buffer.AsSpan(0, n), buffer.AsSpan(n));
            return buffer;
        }, _ => { });

        cancellationToken.ThrowIfCancellationRequested();
        var terrainDepth = depth;
        int drawn = 0;
        if (prepared.Count > 0)
        {
            buildingsWatch.Restart();
            terrainDepth = (float[])depth.Clone();
            drawn = DrawBuildings(projection, prepared, pixels, depth, cancellationToken);
            buildingsWatch.Stop();
        }
        PaintSky(projection, pixels, depth);
        if (_sea > 0 && _eye < 0) PaintSurfaceFromBelow(projection, pixels, depth);
        DrawRidgeLines(height, pixels, depth);

        return new Output
        {
            Projection = projection,
            Pixels = pixels,
            Depth = depth,
            TerrainDepth = terrainDepth,
            Buildings = drawn,
            BuildingsMs = prepared.Count > 0 ? prepareMs + buildingsWatch.ElapsedMilliseconds : prepareMs,
            SkylineAngles = skyAngles,
            SkylineDistances = skyDistances,
        };
    }

    private void RenderColumn(int x, int height, double[] rowTan, byte[] pixels, float[] depth, float[] skyAngles, float[] skyDistances,
        Span<double> us, Span<double> vs)
    {
        ColumnPoints(x, us, vs);
        object? hint = null;
        var distances = _lod.Distances;
        int y = height - 1;
        double maxT = double.NegativeInfinity;
        double skyD = double.NaN;

        bool hasPrev = false;
        double prevT = 0, prevD = 0;
        Rgb prevColor = default;
        // the previous sample's colour is only computed when it is needed (it may stay hidden)
        bool prevColorKnown = false;
        double prevU = 0, prevV = 0;
        TerrainSample prevSample = default;
        int prevIndex = 0;

        for (int i = 0; i < distances.Length; i++)
        {
            double u = us[i], v = vs[i];
            if (!_terrain.TrySample(u, v, _lod.TerrainZooms[i], ref hint, out var s))
                continue;

            double d = distances[i];
            double h = _bathymetry ? s.Elevation : Math.Max(0, s.Elevation);
            double t = (h - _drop[i] - _eye) / d;

            if (t > maxT)
            {
                if (y >= 0 && rowTan[y] <= t)
                {
                    Rgb color = Colorize(s, u, v, d, i, t);
                    if (hasPrev && !prevColorKnown)
                    {
                        prevColor = Colorize(prevSample, prevU, prevV, prevD, prevIndex, prevT);
                        prevColorKnown = true;
                    }

                    while (y >= 0 && rowTan[y] <= t)
                    {
                        double f = hasPrev && t > prevT ? Math.Clamp((rowTan[y] - prevT) / (t - prevT), 0, 1) : 1;
                        int p = y * _width + x;
                        Rgb c = hasPrev ? Rgb.Lerp(prevColor, color, f) : color;
                        pixels[p * 3] = c.R;
                        pixels[p * 3 + 1] = c.G;
                        pixels[p * 3 + 2] = c.B;
                        depth[p] = (float)(hasPrev ? prevD + (d - prevD) * f : d);
                        y--;
                    }

                    prevColor = color;
                    prevColorKnown = true;
                }
                else prevColorKnown = false;

                maxT = t;
                skyD = d;
            }
            else prevColorKnown = false;

            hasPrev = true;
            prevT = t;
            prevD = d;
            prevU = u;
            prevV = v;
            prevSample = s;
            prevIndex = i;
        }

        skyAngles[x] = double.IsNegativeInfinity(maxT) ? float.NaN : (float)(Math.Atan(maxT) * PanoramaGeometry.RadToDeg);
        skyDistances[x] = (float)skyD;
    }

    /// <summary>
    /// Terrain nearer than this is the foreground at the observer's feet: the frame reaches down to where it stops
    /// hiding the terrain behind (a valley floor, the far side of a gorge), not below, meters.
    /// </summary>
    internal const double ForegroundDistance = 250;

    /// <summary>Image height at most this many times its width (and 2400 px, in a standard render).</summary>
    internal const double MaxHeightRatio = 1.5;
    /// <summary>Same, for a compact frame (without <see cref="PanoramaRequest.FullVerticalExtent"/>).</summary>
    internal const double CompactMaxHeightRatio = 0.75;

    /// <summary>
    /// Elevation angle of the image top and image height: a coarse pass over some columns finds the skyline, the
    /// frame keeps some sky above it (room for labels) and some foreground below it. With
    /// <see cref="PanoramaRequest.FullVerticalExtent"/>, the whole terrain below it, down to the edge of the
    /// <see cref="ForegroundDistance"/> foreground: everything farther is drawn above that edge.
    /// </summary>
    /// <param name="buildingsTop">Elevation angle of the highest building roof in the frame, degrees (-∞ for none)</param>
    private (double angleTop, int height) VerticalRange(double buildingsTop, CancellationToken cancellationToken)
    {
        int scale = _request.PixelScale;
        int stride = Math.Max(1, _width / (400 * scale));
        var distances = _lod.Distances;
        int columns = (_width + stride - 1) / stride;
        var maxima = new double[columns];
        var foreground = new double[columns];

        int n = distances.Length;
        Parallel.For(0, columns, new ParallelOptions { CancellationToken = cancellationToken }, () => new double[2 * n], (c, _, buffer) =>
        {
            int x = Math.Min(_width - 1, c * stride);
            var us = buffer.AsSpan(0, n);
            var vs = buffer.AsSpan(n);
            ColumnPoints(x, us, vs);
            object? hint = null;
            double maxT = double.NegativeInfinity, foregroundT = double.NegativeInfinity;
            for (int i = 0; i < n; i += 2)
            {
                if (!_terrain.TrySample(us[i], vs[i], _lod.TerrainZooms[i], ref hint, out var s)) continue;
                double t = ((_bathymetry ? s.Elevation : Math.Max(0, s.Elevation)) - _drop[i] - _eye) / distances[i];
                if (t > maxT) maxT = t;
                if (distances[i] <= ForegroundDistance) foregroundT = maxT;
            }
            maxima[c] = maxT;
            foreground[c] = foregroundT;
            return buffer;
        }, _ => { });

        double maxSky = double.NegativeInfinity, minSky = double.PositiveInfinity;
        foreach (var t in maxima)
        {
            if (double.IsNegativeInfinity(t)) continue;
            double a = Math.Atan(t) * PanoramaGeometry.RadToDeg;
            maxSky = Math.Max(maxSky, a);
            minSky = Math.Min(minSky, a);
        }
        if (double.IsNegativeInfinity(maxSky))
        {
            maxSky = 0;
            minSky = 0;
        }

        double range = maxSky - minSky;
        // a tower near the viewpoint may rise above the skyline
        maxSky = Math.Max(maxSky, buildingsTop);
        // room for labels above the highest summit: about 160 px (of a standard render), at least half a degree
        double top = maxSky + Math.Max(0.5, Math.Max(160 * scale * _degPerPx, 0.15 * range));
        double bottom = minSky - Math.Max(2, 0.6 * range);
        // a valley below the viewpoint: down to its floor, as far as the foreground lets it be seen
        double lowestForeground = foreground.Where(double.IsFinite).DefaultIfEmpty(double.PositiveInfinity).Min();
        if (_request.FullVerticalExtent && double.IsFinite(lowestForeground))
            bottom = Math.Min(bottom, Math.Atan(lowestForeground) * PanoramaGeometry.RadToDeg - 0.5);

        double span = top - bottom;
        double minSpan = Math.Min(_width * 0.18 * _degPerPx, 179);
        // up to taller than wide: a narrow view into a deep valley
        double heightRatio = _request.FullVerticalExtent ? MaxHeightRatio : CompactMaxHeightRatio;
        double maxSpan = Math.Min(Math.Min(_width * heightRatio, 2400 * scale) * _degPerPx, 170);
        if (span < minSpan) bottom = top - minSpan;
        if (span > maxSpan) bottom = top - maxSpan;
        bottom = Math.Max(bottom, -89);
        top = Math.Min(top, 89);

        int height = Math.Max(1, (int)Math.Round((top - bottom) / _degPerPx));
        return (top, height);
    }

    /// <param name="t">Slope of the line of sight to the sample: (h - drop - eye) / d</param>
    private Rgb Colorize(in TerrainSample s, double u, double v, double d, int i, double t)
    {
        Rgb color;
        if (_bathymetry)
        {
            float elevation = (float)(s.Elevation / _exaggeration);
            color = (elevation < 0 ? SeaFloor(elevation) : Palette(elevation, s.Slope)).Scale(0.32 + 0.85 * s.Shade);
            return ThroughSea(color, d, t);
        }
        if (s.Elevation <= 0.5f)
        {
            color = Water;
        }
        else if (_imagery != null && _lod.ImageryZooms != null && _imagery.TrySample(u, v, _lod.ImageryZooms[i], out byte r, out byte g, out byte b))
        {
            color = new Rgb(r, g, b).Scale(0.6 + 0.5 * s.Shade); // flat ground (shade 0.64) keeps ~92 % of the imagery
        }
        else
        {
            color = Palette(s.Elevation, s.Slope).Scale(0.32 + 0.85 * s.Shade);
        }

        return WithHaze(color, d);
    }

    /// <summary>
    /// Sea floor view: haze along the part of the line of sight in the air, sea colour along the part under water (and
    /// the surface itself, crossed from above). Without a sea, the haze along the whole of it.
    /// </summary>
    private Rgb ThroughSea(Rgb color, double distance, double t)
    {
        double water = _sea > 0 ? WaterPath(t, distance) : 0;
        color = WithHaze(color, distance - water);
        if (water <= 0) return color;
        // the surface crossed from above, or being in the water: a share of the opacity even for near terrain
        double alpha = 1 - (1 - _sea * (1 - Math.Exp(-water / SeaClarity))) * (1 - _sea * SurfaceOpacity);
        return Rgb.Lerp(color, SeaWater, alpha);
    }

    /// <summary>
    /// Length of the line of sight below the sea surface, from the eye to <paramref name="distance"/>, meters. The ray is
    /// z(x) = eye + t·x and the surface is at -drop(x) in the renderer's frame (the same curvature and refraction as the
    /// terrain): the ray is under water where a·x² + t·x + eye &lt; 0, a being the drop per squared meter (at x =
    /// distance that is the terrain's own elevation).
    /// </summary>
    internal double WaterPath(double t, double distance)
    {
        double a = Math.Max(_dropPerM2, 1e-15), eye = _eye;
        double disc = t * t - 4 * a * eye;
        if (disc <= 0) return 0;
        // numerically stable roots
        double q = -0.5 * (t + (t >= 0 ? 1 : -1) * Math.Sqrt(disc));
        double r1 = q / a, r2 = q != 0 ? eye / q : r1;
        if (r1 > r2) (r1, r2) = (r2, r1);
        return Math.Max(0, Math.Min(distance, r2) - Math.Max(0, r1));
    }

    /// <summary>Sea floor colours by depth: shelf, slope, abyssal plain, trench (meters, negative).</summary>
    internal static Rgb SeaFloor(float elevation)
    {
        var shelf = new Rgb(150, 178, 160);
        var slope = new Rgb(104, 138, 150);
        var abyss = new Rgb(70, 100, 130);
        var trench = new Rgb(44, 64, 100);
        double depth = -elevation;
        return depth < 200 ? Rgb.Lerp(shelf, slope, depth / 200d * 0.3)
            : depth < 3000 ? Rgb.Lerp(Rgb.Lerp(shelf, slope, 0.3), slope, (depth - 200) / 2800d)
            : depth < 6000 ? Rgb.Lerp(slope, abyss, (depth - 3000) / 3000d)
            : Rgb.Lerp(abyss, trench, Math.Min(1, (depth - 6000) / 4000d));
    }

    /// <summary>Aerial perspective: farther surfaces fade into the haze colour.</summary>
    private static Rgb WithHaze(Rgb color, double distance) => Rgb.Lerp(color, Haze, MaxHaze * (1 - Math.Exp(-distance / HazeDistance)));

    /// <summary>Shaded relief colours: vegetation, alpine meadows, rock on steep slopes and high up, snow.</summary>
    internal static Rgb Palette(float elevation, float slope)
    {
        var low = new Rgb(96, 120, 70);
        var alpine = new Rgb(132, 136, 94);
        var rock = new Rgb(142, 134, 124);
        var snow = new Rgb(238, 241, 245);

        Rgb c = elevation < 1500 ? low
            : elevation < 2300 ? Rgb.Lerp(low, alpine, (elevation - 1500) / 800d)
            : Rgb.Lerp(alpine, rock, Math.Min(1, (elevation - 2300) / 500d));

        // steep slopes are bare rock
        c = Rgb.Lerp(c, rock, Math.Clamp((slope - 32) / 15d, 0, 1));

        // snow on gentle slopes above about 3000 m
        double snowAmount = Math.Clamp((elevation - 2800) / 400d, 0, 1) * Math.Clamp((48 - slope) / 15d, 0, 1);
        return Rgb.Lerp(c, snow, snowAmount);
    }

    private static void PaintSky(PanoramaProjection projection, byte[] pixels, float[] depth)
    {
        int width = projection.Width;
        for (int y = 0; y < projection.Height; y++)
        {
            double angle = projection.AngleAt(y + 0.5);
            double f = Math.Clamp(angle / 30d, 0, 1);
            Rgb sky = Rgb.Lerp(SkyHorizon, SkyZenith, Math.Sqrt(f));
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int p = row + x;
                if (!float.IsPositiveInfinity(depth[p])) continue;
                pixels[p * 3] = sky.R;
                pixels[p * 3 + 1] = sky.G;
                pixels[p * 3 + 2] = sky.B;
            }
        }
    }

    /// <summary>
    /// The eye under the sea: every ray that reaches no terrain leaves the water through the surface, seen as a
    /// translucent ceiling over the sky, with the water in front of it.
    /// </summary>
    private void PaintSurfaceFromBelow(PanoramaProjection projection, byte[] pixels, float[] depth)
    {
        int width = projection.Width;
        for (int y = 0; y < projection.Height; y++)
        {
            double t = Math.Tan(projection.AngleAt(y + 0.5) * PanoramaGeometry.DegToRad);
            double water = WaterPath(t, double.MaxValue);
            double alpha = _sea * (1 - Math.Exp(-water / SeaClarity));
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                int p = row + x;
                if (!float.IsPositiveInfinity(depth[p])) continue;
                var sky = new Rgb(pixels[p * 3], pixels[p * 3 + 1], pixels[p * 3 + 2]);
                var c = Rgb.Lerp(Rgb.Lerp(sky, SeaSurface, _sea), SeaWater, alpha);
                pixels[p * 3] = c.R;
                pixels[p * 3 + 1] = c.G;
                pixels[p * 3 + 2] = c.B;
            }
        }
    }

    /// <summary>
    /// Darkens the top edge of every surface that hides farther terrain (or the sky): the skyline, the ridges in front
    /// of other ridges or of their own slopes, fading with the distance like the terrain. Edges running steeply down
    /// the image need no side test: the depth never decreases up a column (farther terrain is drawn above nearer), so
    /// when a side neighbour is farther, the diagonal one above it is too.
    /// </summary>
    private void DrawRidgeLines(int height, byte[] pixels, float[] depth)
    {
        if (_request.RidgeLineStrength <= 0) return;
        var (ratio, offset) = RidgeThreshold(_request.RidgeLineSensitivity);
        bool Farther(float other, float d) => other > d * ratio + offset;
        // as thick as in a standard render: the farther terrain may be up to `scale` rows above
        int scale = _request.PixelScale;
        double strength = _request.RidgeLineStrength;

        Parallel.For(1, height, y =>
        {
            for (int x = 0; x < _width; x++)
            {
                int p = y * _width + x;
                float d = depth[p];
                if (float.IsPositiveInfinity(d)) continue;
                bool edge = false;
                for (int k = 1; k <= scale && k <= y && !edge; k++)
                {
                    int above = p - k * _width;
                    edge = Farther(depth[above], d)
                        || (x > 0 && Farther(depth[above - 1], d))
                        || (x < _width - 1 && Farther(depth[above + 1], d));
                }
                if (!edge) continue;

                double f = strength * (1 - 0.7 * (1 - Math.Exp(-d / HazeDistance)));
                for (int c = 0; c < 3; c++)
                    pixels[p * 3 + c] = (byte)(pixels[p * 3 + c] * (1 - f));
            }
        });
    }

    /// <summary>
    /// A neighbour is farther across an edge when its distance exceeds d × ratio + offset (meters). Sensitivity 0.5 is
    /// 1.12 d + 150 m; 1 draws a line in front of terrain only 3 % (and 20 m) behind; 0 needs 30 % (and 400 m).
    /// </summary>
    internal static (float ratio, float offset) RidgeThreshold(double sensitivity)
    {
        double t;
        (double ratio, double offset) lo, hi;
        if (sensitivity <= 0.5) { t = sensitivity / 0.5; lo = (1.30, 400); hi = (1.12, 150); }
        else { t = (sensitivity - 0.5) / 0.5; lo = (1.12, 150); hi = (1.03, 20); }
        return ((float)(lo.ratio + (hi.ratio - lo.ratio) * t), (float)(lo.offset + (hi.offset - lo.offset) * t));
    }

    /// <summary>
    /// Places the summits inside the frame and tests their visibility against the depth buffer: a summit is visible
    /// when the terrain drawn at (or just below) its position is the summit itself, not nearer terrain.
    /// </summary>
    public List<PanoramaPeak> PlacePeaks(IEnumerable<PeakCandidate> candidates, Output output)
    {
        var projection = output.Projection;
        double maxDistance = _request.MaxDistanceKm * 1000d;
        var peaks = new List<PanoramaPeak>();

        foreach (var c in candidates)
        {
            double distance = PanoramaGeometry.Distance(_request.Latitude, _request.Longitude, c.Latitude, c.Longitude);
            if (distance < 100 || distance > maxDistance) continue;

            double azimuth = PanoramaGeometry.Bearing(_request.Latitude, _request.Longitude, c.Latitude, c.Longitude);
            double x = projection.XOf(azimuth);
            if (double.IsNaN(x) || x < 0 || x >= projection.Width) continue;

            // the rendered terrain decides where the summit appears; the peak data only gives the displayed elevation
            var (u, v) = ToWorld(c.Latitude, c.Longitude);
            float? terrainElevation = _terrain.TrySample(u, v, _lod.TerrainZoomAt(distance), out var s) ? s.Elevation : null;
            float? placed = terrainElevation ?? c.Elevation;
            if (placed == null) continue;

            double angle = PanoramaGeometry.ElevationAngle(placed.Value, _eye, distance, _request.Refraction);
            double y = projection.YOf(angle);
            if (y < 0 || y >= projection.Height) continue;

            bool visible = IsVisible(output, x, y, distance, out double occluder);
            if (!visible && HiddenByOwnSlope(azimuth, distance, placed.Value, occluder))
            {
                // the mountain is in sight, its top just hides the summit point: label the top that is seen
                visible = true;
                y = TopOfMountain(output, x, y, distance);
                angle = projection.AngleAt(y);
            }

            peaks.Add(new PanoramaPeak
            {
                Name = c.Name,
                Kind = c.Kind,
                Population = c.Population,
                Latitude = c.Latitude,
                Longitude = c.Longitude,
                Elevation = c.Elevation ?? terrainElevation!.Value,
                Distance = distance,
                Azimuth = azimuth,
                ElevationAngle = angle,
                X = x,
                Y = y,
                Visible = visible,
            });
        }
        return peaks;
    }

    /// <summary>
    /// Line of sight from the depth buffer: the summit is hidden when terrain nearer than itself is drawn above it
    /// (more than a pixel higher), in its column and both neighbours. Terrain right below the summit is its own
    /// slope, whatever its distance.
    /// </summary>
    internal static bool IsVisible(Output output, double x, double y, double distance) => IsVisible(output, x, y, distance, out _);

    /// <param name="occluder">When hidden: the distance of the nearest terrain hiding the summit, in the column where
    /// that terrain is the farthest.</param>
    internal static bool IsVisible(Output output, double x, double y, double distance, out double occluder)
    {
        var projection = output.Projection;
        double nearer = distance - Math.Max(150, 0.02 * distance);
        int cx = (int)Math.Floor(x);
        int lastRow = Math.Min(projection.Height - 1, (int)Math.Floor(y - 1));
        occluder = 0;
        for (int xi = cx - 1; xi <= cx + 1; xi++)
        {
            int column = ((xi % projection.Width) + projection.Width) % projection.Width; // 360° views wrap
            double nearest = double.PositiveInfinity;
            for (int yi = 0; yi <= lastRow; yi++)
                nearest = Math.Min(nearest, output.TerrainDepth[yi * projection.Width + column]);
            if (nearest >= nearer) return true;
            occluder = Math.Max(occluder, nearest);
        }
        return false;
    }

    /// <summary>The deepest col allowed between a summit and the terrain hiding it, for that terrain to be its own slope, meters.</summary>
    internal const double MaxColDepth = 100;

    /// <summary>
    /// A summit hidden only by its own slope: from a mountain's foot, its convex face or a shoulder a few hundred
    /// meters nearer often rises above the summit point (DEMs also flatten summits). The summit counts as seen when
    /// the terrain along the line of sight, from the nearest hiding terrain to the summit, has no col deeper than
    /// <see cref="MaxColDepth"/>: no other mountain stands in front.
    /// </summary>
    private bool HiddenByOwnSlope(double azimuth, double distance, double elevation, double occluder)
    {
        if (occluder <= 0 || distance - occluder > Math.Max(1000, 0.1 * distance)) return false;
        int zoom = _lod.TerrainZoomAt(occluder);
        double step = Math.Max(10, PanoramaGeometry.GroundPixelSize(zoom, PanoramaLod.TerrainTileSize, _request.Latitude));
        // a col: terrain lower than both a top before it and the summit after it
        double highest = double.NegativeInfinity;
        for (double d = occluder; d < distance; d += step)
        {
            var (lat, lon) = PanoramaGeometry.Destination(_request.Latitude, _request.Longitude, azimuth, d);
            var (u, v) = ToWorld(lat, lon);
            if (!_terrain.TrySample(u, v, zoom, out var s)) return false;
            highest = Math.Max(highest, s.Elevation);
            if (Math.Min(highest, elevation) - s.Elevation > MaxColDepth) return false;
        }
        return true;
    }

    /// <summary>
    /// The top of the mountain drawn over a hidden summit: going up its column from the summit point, the last row
    /// that is still the mountain (not the sky, nor farther terrain).
    /// </summary>
    private static double TopOfMountain(Output output, double x, double y, double distance)
    {
        var projection = output.Projection;
        int column = (((int)Math.Floor(x) % projection.Width) + projection.Width) % projection.Width;
        double farthest = distance + Math.Max(150, 0.02 * distance);
        int row = Math.Min(projection.Height - 1, (int)Math.Floor(y));
        while (row > 0 && output.TerrainDepth[(row - 1) * projection.Width + column] <= farthest) row--;
        return row;
    }

    internal readonly record struct Rgb(byte R, byte G, byte B)
    {
        public static Rgb Lerp(Rgb a, Rgb b, double t) => new(
            (byte)Math.Clamp(a.R + (b.R - a.R) * t + 0.5, 0, 255),
            (byte)Math.Clamp(a.G + (b.G - a.G) * t + 0.5, 0, 255),
            (byte)Math.Clamp(a.B + (b.B - a.B) * t + 0.5, 0, 255));

        public Rgb Scale(double f) => new(
            (byte)Math.Clamp(R * f + 0.5, 0, 255),
            (byte)Math.Clamp(G * f + 0.5, 0, 255),
            (byte)Math.Clamp(B * f + 0.5, 0, 255));
    }
}
