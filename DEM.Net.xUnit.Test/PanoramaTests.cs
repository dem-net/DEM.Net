using System;
using System.Collections.Generic;
using System.Linq;
using DEM.Net.Core;
using DEM.Net.Core.Panorama;
using Xunit;

namespace DEM.Net.Test;

public class PanoramaTests
{
    private const double Lat0 = 45.9, Lon0 = 6.9;

    /// <summary>A plain at 500 m with cone shaped mountains (no tiles, no network).</summary>
    private sealed class ConeTerrain(params (double lat, double lon, double height, double radius)[] cones) : IPanoramaTerrain
    {
        public bool TrySample(double u, double v, int zoom, out TerrainSample sample)
        {
            double lon = u * 360 - 180;
            double lat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * v))) * PanoramaGeometry.RadToDeg;
            double h = 500;
            foreach (var c in cones)
            {
                double d = PanoramaGeometry.Distance(lat, lon, c.lat, c.lon);
                h = Math.Max(h, 500 + c.height * Math.Max(0, 1 - d / c.radius));
            }
            sample = new TerrainSample { Elevation = (float)h, Shade = 0.7f, Slope = 20 };
            return true;
        }
    }

    private static (double lat, double lon) At(double azimuth, double km) => PanoramaGeometry.Destination(Lat0, Lon0, azimuth, km * 1000);

    [Fact(DisplayName = "Curvature drop with standard refraction")]
    public void CurvatureDrop()
    {
        // 100 km: 10^10 / (2 × 6 371 008.8) × 0.87 = 682.8 m
        Assert.Equal(682.8, PanoramaGeometry.CurvatureDrop(100_000, 0.13), 1);
        Assert.Equal(0, PanoramaGeometry.CurvatureDrop(0, 0.13));
    }

    [Theory(DisplayName = "Destination, distance and bearing agree")]
    [InlineData(0, 10_000)]
    [InlineData(135, 85_000)]
    [InlineData(300, 199_000)]
    public void DestinationRoundTrip(double azimuth, double distance)
    {
        var (lat, lon) = PanoramaGeometry.Destination(Lat0, Lon0, azimuth, distance);
        Assert.Equal(distance, PanoramaGeometry.Distance(Lat0, Lon0, lat, lon), 3);
        Assert.Equal(azimuth, PanoramaGeometry.Bearing(Lat0, Lon0, lat, lon), 6);
    }

    [Fact(DisplayName = "Distances grow, terrain gets coarser with distance")]
    public void Lod()
    {
        var lod = new PanoramaLod(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Fov = 90, Width = 1600, MaxDistanceKm = 200 });
        Assert.Equal(PanoramaLod.StartDistance, lod.Distances[0]);
        Assert.InRange(lod.Distances[^1], 199_000, 200_000);
        for (int i = 1; i < lod.Distances.Length; i++)
        {
            Assert.True(lod.Distances[i] > lod.Distances[i - 1]);
            Assert.True(lod.TerrainZooms[i] <= lod.TerrainZooms[i - 1]);
        }
        Assert.Equal(PanoramaLod.TerrainMaxZoom, lod.TerrainZooms[0]);
        Assert.InRange(lod.TerrainZooms[^1], 7, 9);
        Assert.InRange(lod.Distances.Length, 1000, 8000);

        var draft = new PanoramaLod(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Fov = 90, Width = 1600, MaxDistanceKm = 200, Draft = true });
        Assert.True(draft.Distances.Length < lod.Distances.Length / 2);
    }

    [Theory(DisplayName = "Listed tiles cover every ray sample")]
    [InlineData(0, 90, 100, false)]
    [InlineData(350, 360, 200, false)]
    [InlineData(200, 30, 60, true)]
    public void TilesCoverRays(double azimuth, double fov, double km, bool draft)
    {
        var request = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = azimuth, Fov = fov, MaxDistanceKm = km, Draft = draft };
        var lod = new PanoramaLod(request);
        var keys = PanoramaTileEnumerator.Tiles(request, lod.Distances, lod.TerrainZooms, PanoramaLod.TerrainTileSize);
        Assert.InRange(keys.Count, 1, PanoramaService.MaxTerrainTiles);

        var random = new Random(42);
        for (int n = 0; n < 20_000; n++)
        {
            int i = random.Next(lod.Distances.Length);
            double az = azimuth - fov / 2 + random.NextDouble() * fov;
            var (lat, lon) = PanoramaGeometry.Destination(Lat0, Lon0, az, lod.Distances[i]);
            int z = lod.TerrainZooms[i];
            var (px, py) = PanoramaGeometry.ToGlobalPixel(lat, lon, z, PanoramaLod.TerrainTileSize);
            var key = new TileKey(z, (int)Math.Floor(px / PanoramaLod.TerrainTileSize), (int)Math.Floor(py / PanoramaLod.TerrainTileSize));
            Assert.Contains(key, keys);
        }
    }

    [Fact(DisplayName = "Flat tile: no slope, sun at 40° gives sin(40°)")]
    public void FlatTileShading()
    {
        const int size = 16;
        var tile = new TerrainTile(new TileKey(12, 2120, 1460), Enumerable.Repeat(1000f, size * size).ToArray(), size);
        Assert.All(tile.Slope, s => Assert.Equal(0, s));
        Assert.All(tile.Shade, s => Assert.Equal(Math.Round(Math.Sin(40 * Math.PI / 180) * 255), s, 0));
    }

    [Fact(DisplayName = "Tile set samples bilinearly, across tile edges")]
    public void TileSetSampling()
    {
        const int size = PanoramaLod.TerrainTileSize, z = 10;
        // two adjacent tiles, west at 100 m, east at 300 m
        var west = new TerrainTile(new TileKey(z, 500, 300), Enumerable.Repeat(100f, size * size).ToArray(), size);
        var east = new TerrainTile(new TileKey(z, 501, 300), Enumerable.Repeat(300f, size * size).ToArray(), size);
        var set = new TerrainTileSet(new Dictionary<TileKey, TerrainTile> { [west.Key] = west, [east.Key] = east });
        double world = (1L << z) * (double)size;

        // exactly on the shared edge: half way between the last west and first east pixel centres
        Assert.True(set.TrySample(501 * size / world, (300 * size + 100.5) / world, z, out var edge));
        Assert.Equal(200, edge.Elevation, 3);
        Assert.True(set.TrySample((500 * size + 10.5) / world, (300 * size + 10.5) / world, z, out var inside));
        Assert.Equal(100, inside.Elevation, 3);
        Assert.False(set.TrySample(502.5 * size / world, 300.5 * size / world, z, out _));
    }

    [Fact(DisplayName = "A summit behind a higher, nearer one is hidden; others are visible")]
    public void PeakVisibility()
    {
        var big = At(0, 20);      // 3000 m above the plain, 20 km north
        var hidden = At(0, 40);   // 1500 m above the plain, right behind it
        var aside = At(30, 40);   // 1500 m above the plain, 40 km NNE, nothing in front
        var town = At(45, 30);    // on the plain, 30 km NE
        var terrain = new ConeTerrain(
            (big.lat, big.lon, 3000, 8000),
            (hidden.lat, hidden.lon, 1500, 6000),
            (aside.lat, aside.lon, 1500, 6000));

        var request = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = 10, Fov = 90, Width = 900, MaxDistanceKm = 60 };
        var lod = new PanoramaLod(request);
        var renderer = new PanoramaRenderer(request, lod, terrain, null, 502);
        var output = renderer.Render();
        var peaks = renderer.PlacePeaks(
        [
            new PeakCandidate("Big", big.lat, big.lon, 3500),
            new PeakCandidate("Hidden", hidden.lat, hidden.lon, 2000),
            new PeakCandidate("Aside", aside.lat, aside.lon, 2000),
            new PeakCandidate("Behind me", At(180, 10).lat, At(180, 10).lon, 900),
            new PeakCandidate("Town", town.lat, town.lon, null, "town", 12_000),
        ], output);

        Assert.Equal(4, peaks.Count); // "Behind me" is out of frame
        Assert.True(peaks.Single(p => p.Name == "Big").Visible);
        Assert.False(peaks.Single(p => p.Name == "Hidden").Visible);
        Assert.True(peaks.Single(p => p.Name == "Aside").Visible);

        // a place has no elevation of its own: it sits on the terrain, and keeps its kind and population
        var townPeak = peaks.Single(p => p.Name == "Town");
        Assert.Equal("town", townPeak.Kind);
        Assert.Equal(12_000, townPeak.Population);
        Assert.Null(peaks.Single(p => p.Name == "Big").Kind);
        Assert.InRange(townPeak.Elevation, 400, 600);

        // the big summit is at the top of the skyline, where expected
        var bigPeak = peaks.Single(p => p.Name == "Big");
        double expected = PanoramaGeometry.ElevationAngle(3500, 502, 20_000, request.Refraction);
        Assert.Equal(expected, bigPeak.ElevationAngle, 1);
        Assert.Equal(expected, output.SkylineAngles[(int)bigPeak.X], 1);
        Assert.InRange(output.SkylineDistances[(int)bigPeak.X], 19_000, 20_500);
        Assert.Equal(350, bigPeak.X, 1); // azimuth 0 in a frame from -35° to 55° at 0.1°/px

        // sky above the summit, terrain below
        int w = output.Projection.Width;
        Assert.True(float.IsPositiveInfinity(output.Depth[((int)bigPeak.Y - 5) * w + (int)bigPeak.X]));
        Assert.False(float.IsPositiveInfinity(output.Depth[((int)bigPeak.Y + 5) * w + (int)bigPeak.X]));
        Assert.InRange(output.Projection.Height, (int)(0.18 * w), (int)(0.75 * w));
    }

    [Fact(DisplayName = "The frame reaches down to the valley floor seen from above it")]
    public void ValleyBelow()
    {
        var big = At(0, 20);
        var terrain = new ConeTerrain((big.lat, big.lon, 3000, 8000));
        // the eye 100 m above the plain: the ground 250 m away is 21.8° down, everything farther is drawn above it
        var request = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = 0, Fov = 90, Width = 900, MaxDistanceKm = 60 };
        var output = new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, 600).Render();
        var p = output.Projection;
        Assert.InRange(p.AngleAt(p.Height), -23, -21.5);
        Assert.True(p.Height <= PanoramaRenderer.MaxHeightRatio * p.Width);
        // the bottom row shows the foreground, not farther terrain
        Assert.True(output.Depth[(p.Height - 1) * p.Width + p.Width / 2] <= PanoramaRenderer.ForegroundDistance);

        // on the plain itself, the frame is as before: a little below the lowest skyline
        var flat = new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, 502).Render().Projection;
        Assert.InRange(flat.AngleAt(flat.Height), -8, -1);

        // a compact frame: as before, the valley cut
        var compactRequest = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = 0, Fov = 90, Width = 900, MaxDistanceKm = 60, FullVerticalExtent = false };
        var compact = new PanoramaRenderer(compactRequest, new PanoramaLod(compactRequest), terrain, null, 600).Render().Projection;
        Assert.True(compact.AngleAt(compact.Height) > -15);
        Assert.True(compact.Height < p.Height);
    }

    [Fact(DisplayName = "A summit hidden by its own shoulder is seen; one hidden by another top across a col is not")]
    public void PeakBehindItsShoulder()
    {
        // a broad mountain 10 km north whose shoulder, 400 m nearer, rises just above the summit point
        var summit = At(0, 10);
        var shoulder = At(0, 9.6);
        // a summit 10 km NNE with a separate, nearer top in front of it, a deep col between them
        var behind = At(30, 10);
        var front = At(30, 9.3);
        var terrain = new ConeTerrain(
            (summit.lat, summit.lon, 2000, 8000),
            (shoulder.lat, shoulder.lon, 2100, 1500),
            (behind.lat, behind.lon, 2000, 1500),
            (front.lat, front.lon, 2100, 600));

        var request = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = 10, Fov = 90, Width = 900, MaxDistanceKm = 30 };
        var renderer = new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, 502);
        var output = renderer.Render();
        var peaks = renderer.PlacePeaks(
        [
            new PeakCandidate("Summit", summit.lat, summit.lon, 2500),
            new PeakCandidate("Behind", behind.lat, behind.lon, 2500),
        ], output);

        var seen = peaks.Single(p => p.Name == "Summit");
        Assert.False(PanoramaRenderer.IsVisible(output, seen.X, output.Projection.YOf(PanoramaGeometry.ElevationAngle(2500, 502, seen.Distance, request.Refraction)), seen.Distance));
        Assert.True(seen.Visible);
        // labelled on the top that is seen: the shoulder, with the sky right above it
        Assert.Equal(output.SkylineAngles[(int)seen.X], seen.ElevationAngle, 0);
        int w = output.Projection.Width;
        Assert.True(float.IsPositiveInfinity(output.Depth[((int)seen.Y - 2) * w + (int)seen.X]));

        var hidden = peaks.Single(p => p.Name == "Behind");
        Assert.False(PanoramaRenderer.IsVisible(output, hidden.X, hidden.Y, hidden.Distance, out double occluder));
        Assert.InRange(occluder, 9000, 9500); // close enough to be its shoulder, but a col lies between
        Assert.False(hidden.Visible);
    }

    [Fact(DisplayName = "360° view wraps around")]
    public void FullCircle()
    {
        var north = At(0, 20);
        var terrain = new ConeTerrain((north.lat, north.lon, 2000, 8000));
        var request = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = 180, Fov = 360, Width = 1440, MaxDistanceKm = 30 };
        var renderer = new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, 502);
        var output = renderer.Render();
        var peak = Assert.Single(renderer.PlacePeaks([new PeakCandidate("N", north.lat, north.lon, null)], output));
        // left edge is azimuth 0: north is at the edge
        Assert.True(peak.X < 1 || peak.X > 1439);
        Assert.True(peak.Visible);
        Assert.Equal(2500, peak.Elevation, 0); // no peak data elevation: the terrain's
    }

    [Fact(DisplayName = "Vector atan matches Math.Atan")]
    public void VectorAtan()
    {
        var rng = new Random(7);
        int lanes = System.Numerics.Vector<double>.Count;
        double worst = 0;
        for (int k = 0; k < 20000; k++)
        {
            var x = new double[lanes];
            for (int j = 0; j < lanes; j++)
                x[j] = (k % 4) switch { 0 => rng.NextDouble() * 0.7, 1 => rng.NextDouble() * 3, 2 => rng.NextDouble() * 1e4, _ => 1e-12 * rng.NextDouble() } * (rng.Next(2) == 0 ? -1 : 1);
            var r = PanoramaVectorMath.Atan(new System.Numerics.Vector<double>(x));
            for (int j = 0; j < lanes; j++)
                worst = Math.Max(worst, Math.Abs(r[j] - Math.Atan(x[j])));
        }
        Assert.True(worst < 1e-15, $"max error {worst}");
        Assert.Equal(Math.PI / 4, PanoramaVectorMath.Atan(System.Numerics.Vector<double>.One)[0], 15);
    }

    [Theory(DisplayName = "Column points match the scalar geometry")]
    [InlineData(45.9339, 6.8378, 140, 100, 100)]
    [InlineData(-33.9, 179.9, 90, 360, 200)] // crosses the antimeridian: u wraps
    [InlineData(84, -20, 0, 360, 200)]
    [InlineData(-84, 100, 200, 30, 5)]
    public void ColumnPoints(double lat, double lon, double azimuth, double fov, double km)
    {
        var request = new PanoramaRequest { Latitude = lat, Longitude = lon, Azimuth = azimuth, Fov = fov, MaxDistanceKm = km, Width = 800 };
        var lod = new PanoramaLod(request);
        var renderer = new PanoramaRenderer(request, lod, new ConeTerrain(), null, 0);
        int n = lod.Distances.Length;
        var us = new double[n];
        var vs = new double[n];
        double worst = 0;
        for (int x = 0; x < request.RenderWidth; x += 7)
        {
            renderer.ColumnPoints(x, us, vs);
            for (int i = 0; i < n; i++)
            {
                renderer.PointAt(x, i, out double u, out double v);
                double du = Math.Abs(us[i] - u);
                worst = Math.Max(worst, Math.Max(Math.Min(du, 1 - du), Math.Abs(vs[i] - v)));
            }
        }
        // 1e-12 of the world is 1/400 of a pixel at zoom 13 (512 px tiles)
        Assert.True(worst < 1e-12, $"max difference {worst}");
    }

    [Fact(DisplayName = "Request validation")]
    public void Validation()
    {
        Assert.Null(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = 89, Longitude = Lon0 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Fov = 5 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, MaxDistanceKm = 250 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Width = 5000 }.Validate());
        Assert.Equal(PanoramaRequest.MaxDraftWidth, new PanoramaRequest { Width = 3000, Draft = true }.RenderWidth);
        Assert.Equal(8000, new PanoramaRequest { Width = 4000, HighQuality = true }.RenderWidth);
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Draft = true, HighQuality = true }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, RidgeLineStrength = 1.5 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, RidgeLineSensitivity = -0.1 }.Validate());
    }

    [Fact(DisplayName = "Ridge lines: today's threshold at sensitivity 0.5, more lines when higher, none at strength 0")]
    public void RidgeLines()
    {
        Assert.Equal((1.12f, 150f), PanoramaRenderer.RidgeThreshold(0.5));
        Assert.True(PanoramaRenderer.RidgeThreshold(1).ratio < PanoramaRenderer.RidgeThreshold(0.5).ratio);
        Assert.True(PanoramaRenderer.RidgeThreshold(0).offset > PanoramaRenderer.RidgeThreshold(0.5).offset);

        // a spur 10 km away in front of its mountain 600 m behind: too close for the default threshold (11 350 m)
        var spur = At(0, 10);
        var mountain = At(0, 10.6);
        var terrain = new ConeTerrain((spur.lat, spur.lon, 1400, 900), (mountain.lat, mountain.lon, 2200, 4000));
        byte[] Render(double strength, double sensitivity)
        {
            var request = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = 0, Fov = 40, Width = 800, MaxDistanceKm = 30,
                RidgeLineStrength = strength, RidgeLineSensitivity = sensitivity };
            return new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, 502).Render().Pixels;
        }

        var none = Render(0, 0.5);
        int Lines(byte[] pixels) => Enumerable.Range(0, none.Length).Count(i => pixels[i] != none[i]);
        int normal = Lines(Render(0.5, 0.5)), sensitive = Lines(Render(0.5, 1));
        Assert.True(normal > 0); // the skyline
        Assert.True(sensitive > normal + 100, $"{normal} -> {sensitive}");
    }

    private static Core.Imagery.ImageryProvider TestImagery(int maxZoom = 19) => new() { Name = "test", TileSize = 256, MaxZoom = maxZoom };

    [Fact(DisplayName = "High quality: finer steps and imagery, the terrain of a standard render")]
    public void HighQualityLod()
    {
        var standard = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Fov = 60, Width = 1600, MaxDistanceKm = 100, Imagery = TestImagery() };
        var high = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Fov = 60, Width = 1600, MaxDistanceKm = 100, Imagery = TestImagery(), HighQuality = true };
        var s = new PanoramaLod(standard);
        var h = new PanoramaLod(high);

        Assert.True(h.Distances.Length > 1.5 * s.Distances.Length);
        Assert.Equal(s.DegreesPerPixel / 2, h.DegreesPerPixel, 12);
        // same terrain zoom at every distance
        for (int i = 0; i < h.Distances.Length; i += 50)
            Assert.Equal(s.TerrainZoomAt(h.Distances[i]), h.TerrainZooms[i]);
        // the foreground one zoom further, the rest one zoom finer
        Assert.Equal(18, s.ImageryZooms![0]);
        Assert.Equal(19, h.ImageryZooms![0]);
        int Imagery(PanoramaLod lod, double d) => lod.ImageryZooms![Array.FindIndex(lod.Distances, x => x >= d)];
        Assert.Equal(Imagery(s, 20_000) + 1, Imagery(h, 20_000));
        // a provider's own maximum still applies
        Assert.Equal(17, new PanoramaLod(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Imagery = TestImagery(17), HighQuality = true }).ImageryZooms![0]);
    }

    [Fact(DisplayName = "Coarsening imagery from a distance keeps the foreground")]
    public void CoarsenFromDistance()
    {
        var lod = new PanoramaLod(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Fov = 60, MaxDistanceKm = 50, Imagery = TestImagery(), HighQuality = true });
        int[] before = [.. lod.ImageryZooms!];
        lod.CoarsenImagery(PanoramaLod.HighQualityNearField);
        for (int i = 0; i < before.Length; i++)
            Assert.Equal(lod.Distances[i] < PanoramaLod.HighQualityNearField ? before[i] : Math.Max(1, before[i] - 1), lod.ImageryZooms![i]);
    }

    [Fact(DisplayName = "Imagery: nearest pixel, or bilinear between pixel centres")]
    public void ImagerySampling()
    {
        const int size = 4, z = 10;
        // columns 0, 1 black, columns 2, 3 white
        var rgb = new byte[size * size * 3];
        for (int y = 0; y < size; y++)
            for (int x = 2; x < size; x++)
                rgb[(y * size + x) * 3] = rgb[(y * size + x) * 3 + 1] = rgb[(y * size + x) * 3 + 2] = 200;
        var tile = new ImageryTile(new TileKey(z, 10, 20), rgb, size);
        var tiles = new Dictionary<TileKey, ImageryTile> { [tile.Key] = tile };
        double world = (1L << z) * (double)size;
        // on the boundary between columns 1 and 2, row 1
        double u = (10 * size + 2) / world, v = (20 * size + 1.5) / world;

        Assert.True(new ImageryTileSet(tiles, size).TrySample(u, v, z, out byte r, out _, out _));
        Assert.Equal(200, r);
        Assert.True(new ImageryTileSet(tiles, size, bilinear: true).TrySample(u, v, z, out r, out _, out _));
        Assert.Equal(100, r);
        // pixel centre: the pixel itself
        Assert.True(new ImageryTileSet(tiles, size, bilinear: true).TrySample((10 * size + 0.5) / world, v, z, out r, out _, out _));
        Assert.Equal(0, r);
    }

    [Fact(DisplayName = "High quality: the same frame at twice the resolution")]
    public void HighQualityFrame()
    {
        var big = At(0, 20);
        var hidden = At(0, 40);
        var terrain = new ConeTerrain((big.lat, big.lon, 3000, 8000), (hidden.lat, hidden.lon, 1500, 6000));
        PeakCandidate[] candidates = [new("Big", big.lat, big.lon, 3500), new("Hidden", hidden.lat, hidden.lon, 2000)];

        PanoramaRenderer.Output Render(bool high, out List<PanoramaPeak> peaks)
        {
            var request = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = 10, Fov = 90, Width = 900, MaxDistanceKm = 60, HighQuality = high };
            var renderer = new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, 502);
            var output = renderer.Render();
            peaks = renderer.PlacePeaks(candidates, output);
            return output;
        }

        var s = Render(false, out var sPeaks);
        var h = Render(true, out var hPeaks);
        Assert.Equal(2 * s.Projection.Width, h.Projection.Width);
        Assert.InRange(h.Projection.Height, 2 * s.Projection.Height - 2, 2 * s.Projection.Height + 2);
        Assert.Equal(s.Projection.AngleTop, h.Projection.AngleTop, 1);
        Assert.Equal(2 * sPeaks.Single(p => p.Name == "Big").X, hPeaks.Single(p => p.Name == "Big").X, 1);
        Assert.True(hPeaks.Single(p => p.Name == "Big").Visible);
        Assert.False(hPeaks.Single(p => p.Name == "Hidden").Visible);
    }

    /// <summary>A box building centred <paramref name="distance"/> meters away, its sides facing the cardinal directions.</summary>
    private static PanoramaBuilding Box(double azimuth, double distance, double size, float height, uint[]? colors = null)
    {
        var (lat, lon) = PanoramaGeometry.Destination(Lat0, Lon0, azimuth, distance);
        double dLat = size / 2 / (PanoramaGeometry.EarthRadius * PanoramaGeometry.DegToRad);
        double dLon = dLat / Math.Cos(lat * PanoramaGeometry.DegToRad);
        double[] lats = [lat - dLat, lat - dLat, lat + dLat, lat + dLat];
        double[] lons = [lon - dLon, lon + dLon, lon + dLon, lon - dLon];
        // 0-3 the ground ring, 4-7 the roof ring
        int[] indices = [4, 5, 6, 4, 6, 7];
        var walls = new List<int>(indices);
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4;
            walls.AddRange([i, j, j + 4, i, j + 4, i + 4]);
        }
        return new PanoramaBuilding
        {
            Latitudes = [.. lats, .. lats],
            Longitudes = [.. lons, .. lons],
            Heights = [0, 0, 0, 0, height, height, height, height],
            Indices = [.. walls],
            Colors = colors,
        };
    }

    private static (PanoramaRenderer renderer, PanoramaRenderer.Output output) RenderBuildings(IPanoramaTerrain terrain, IReadOnlyList<PanoramaBuilding> buildings,
        double azimuth = 0, double fov = 60, int width = 600, double buildingsKm = 5)
    {
        var request = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = azimuth, Fov = fov, Width = width, MaxDistanceKm = 30,
            Buildings = true, BuildingsMaxDistanceKm = buildingsKm };
        var renderer = new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, 502);
        return (renderer, renderer.Render(buildings));
    }

    private static int PixelAt(PanoramaRenderer.Output output, double azimuth, double angle)
    {
        var p = output.Projection;
        return (int)Math.Floor(p.YOf(angle)) * p.Width + (int)Math.Floor(p.XOf(azimuth));
    }

    [Fact(DisplayName = "Buildings: a box in front is drawn on the terrain, at its distance, up to its roof")]
    public void BuildingInFront()
    {
        // on the plain at 500 m, eye at 502: 40 m wide, 30 m tall, its front 480 m away
        var (_, output) = RenderBuildings(new ConeTerrain(), [Box(0, 500, 40, 30)]);
        Assert.Equal(1, output.Buildings);

        double top = PanoramaGeometry.ElevationAngle(530, 502, 480, 0.13); // 3.3°
        int wall = PixelAt(output, 0, top / 2);
        Assert.InRange(output.Depth[wall], 470, 500);
        Assert.True(float.IsPositiveInfinity(output.TerrainDepth[wall])); // the sky, without the building
        Assert.NotEqual(output.Pixels[wall * 3 + 2], output.Pixels[(wall - 40 * output.Projection.Width) * 3 + 2]); // not the sky colour above
        Assert.True(float.IsPositiveInfinity(output.Depth[PixelAt(output, 0, top + 0.5)]));
        // beside it, the sky
        Assert.True(float.IsPositiveInfinity(output.Depth[PixelAt(output, 10, top / 2)]));
        // the wall reaches the ground: the plain right below it is hidden
        Assert.InRange(output.Depth[PixelAt(output, 0, -0.05)], 470, 500);
    }

    [Fact(DisplayName = "Buildings: hidden behind a mountain, hiding the mountain in front of it")]
    public void BuildingsAndTerrainOcclusion()
    {
        var hill = At(0, 2);
        var terrain = new ConeTerrain((hill.lat, hill.lon, 1000, 1500));

        var (_, behind) = RenderBuildings(terrain, [Box(0, 4000, 40, 30)]);
        Assert.Equal(0, behind.Buildings);
        Assert.Equal(behind.TerrainDepth, behind.Depth);

        // 60 m tall, 300 m away: over the hill's slope
        var (_, front) = RenderBuildings(terrain, [Box(0, 300, 40, 60)]);
        Assert.Equal(1, front.Buildings);
        int p = PixelAt(front, 0, 5);
        Assert.InRange(front.TerrainDepth[p], 500, 2000); // the hill's slope starts 500 m away
        Assert.InRange(front.Depth[p], 270, 300);
    }

    [Fact(DisplayName = "Buildings: a 360° view draws a building across north on both edges")]
    public void BuildingAcrossNorth()
    {
        var (_, output) = RenderBuildings(new ConeTerrain(), [Box(0, 400, 60, 30)], azimuth: 180, fov: 360, width: 1440);
        Assert.Equal(1, output.Buildings);
        var p = output.Projection;
        int row = (int)p.YOf(2) * p.Width;
        Assert.InRange(output.Depth[row], 370, 400);
        Assert.InRange(output.Depth[row + p.Width - 1], 370, 400);
    }

    [Fact(DisplayName = "Buildings: a tower near the viewpoint raises the frame; far buildings are not drawn")]
    public void BuildingsFrameAndDistance()
    {
        var (_, plain) = RenderBuildings(new ConeTerrain(), []);
        var (_, tower) = RenderBuildings(new ConeTerrain(), [Box(0, 160, 20, 200)]);
        double top = PanoramaGeometry.ElevationAngle(700, 502, 150, 0.13); // 52.9°
        Assert.True(plain.Projection.AngleTop < top);
        Assert.True(tower.Projection.AngleTop > top, $"{tower.Projection.AngleTop}");
        Assert.True(float.IsPositiveInfinity(tower.Depth[PixelAt(tower, 0, top + 0.5)]));
        Assert.InRange(tower.Depth[PixelAt(tower, 0, top - 1)], 140, 170);

        var (_, far) = RenderBuildings(new ConeTerrain(), [Box(0, 3000, 100, 80)], buildingsKm: 2);
        Assert.Equal(0, far.Buildings);
        var (_, near) = RenderBuildings(new ConeTerrain(), [Box(0, 3000, 100, 80)], buildingsKm: 5);
        Assert.Equal(1, near.Buildings);
    }

    [Fact(DisplayName = "Buildings: own colours, lit by the sun; malformed meshes are ignored")]
    public void BuildingColors()
    {
        // the south face, seen from the south: lit less than the roof by a north-west sun, not black
        var (_, output) = RenderBuildings(new ConeTerrain(), [Box(0, 500, 40, 30, [.. Enumerable.Repeat(0xFF0000u, 8)])]);
        int wall = PixelAt(output, 0, 1.5);
        Assert.InRange(output.Pixels[wall * 3], 90, 255);
        Assert.InRange(output.Pixels[wall * 3 + 1], 0, 40);

        var broken = new PanoramaBuilding { Latitudes = [Lat0, Lat0, Lat0], Longitudes = [Lon0, Lon0, Lon0], Heights = [0, 0], Indices = [0, 1, 2] };
        var outOfRange = Box(0, 500, 40, 30) is var b ? new PanoramaBuilding { Latitudes = b.Latitudes, Longitudes = b.Longitudes, Heights = b.Heights, Indices = [0, 1, 99] } : null!;
        var (_, ignored) = RenderBuildings(new ConeTerrain(), [broken, outOfRange]);
        Assert.Equal(0, ignored.Buildings);
    }

    [Fact(DisplayName = "Buildings: labels are tested against the terrain, a town is not hidden by its own houses")]
    public void BuildingsAndLabels()
    {
        var town = At(0, 1.5);
        var (renderer, output) = RenderBuildings(new ConeTerrain(), [Box(0, 600, 200, 25)]);
        var peak = Assert.Single(renderer.PlacePeaks([new PeakCandidate("Town", town.lat, town.lon, null, "town")], output));
        Assert.True(peak.Visible);
    }

    [Fact(DisplayName = "Buildings: request validation")]
    public void BuildingsValidation()
    {
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, BuildingsMaxDistanceKm = 0.1 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, BuildingsMaxDistanceKm = 20 }.Validate());
        Assert.Null(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Buildings = true, BuildingsMaxDistanceKm = 15 }.Validate());
        Assert.Equal(5000, new PanoramaRequest { MaxDistanceKm = 5, BuildingsMaxDistanceKm = 15 }.BuildingsMaxDistance);
    }
}

// Downloads Mapterhorn tiles: excluded from CI (dotnet test --filter Category!=Network)
[Trait("Category", "Network")]
public class PanoramaRenderTests(DemNetFixture fixture) : IClassFixture<DemNetFixture>
{
    private readonly PanoramaService _panorama = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<PanoramaService>(fixture.ServiceProvider);

    [Theory(DisplayName = "Mont Blanc seen from Le Brévent")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async System.Threading.Tasks.Task MontBlancFromBrevent(bool draft, bool highQuality)
    {
        var request = new PanoramaRequest { Latitude = 45.9339, Longitude = 6.8378, Azimuth = 140, Fov = 100, MaxDistanceKm = 100, Draft = draft, HighQuality = highQuality };
        IReadOnlyList<PeakCandidate> candidates =
        [
            new("Mont Blanc", 45.83265, 6.86517, 4807),
            new("Aiguille du Midi", 45.87862, 6.88746, 3842),
            new("Aiguille Verte", 45.93465, 6.97052, 4122),
            // Dôme du Goûter, right in front of Mont Blanc's summit seen from here? No: west of it, visible
            new("Dôme du Goûter", 45.84278, 6.84167, 4304),
        ];

        var result = await _panorama.RenderAsync(request, _ => candidates);
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"panorama-brevent{(draft ? "-draft" : highQuality ? "-hq" : "")}.jpg");
        await System.IO.File.WriteAllBytesAsync(file, result.Image);

        Assert.InRange(result.GroundElevation, 2500, 2540); // Le Brévent, 2525 m
        Assert.True(result.Peaks.Single(p => p.Name == "Mont Blanc").Visible);
        Assert.True(result.Peaks.Single(p => p.Name == "Aiguille du Midi").Visible);
        Assert.Equal(request.RenderWidth, result.Projection.Width);
    }

    [Fact(DisplayName = "Machu Picchu: the frame reaches down into the Urubamba gorge")]
    public async System.Threading.Tasks.Task MachuPicchuGorge()
    {
        var request = new PanoramaRequest { Latitude = -13.16561, Longitude = -72.54497, Azimuth = 358.4, Fov = 90, Width = 1620, MaxDistanceKm = 100 };
        var result = await _panorama.RenderAsync(request);
        var p = result.Projection;
        // the slope drops about 26° below the eye within 250 m; a compact frame stops at -1°
        Assert.InRange(p.AngleAt(p.Height), -28, -24);
        var compact = (await _panorama.RenderAsync(new PanoramaRequest { Latitude = -13.16561, Longitude = -72.54497, Azimuth = 358.4, Fov = 90, Width = 1620, MaxDistanceKm = 100, FullVerticalExtent = false })).Projection;
        Assert.InRange(compact.AngleAt(compact.Height), -3, 0);
    }

    [Fact(DisplayName = "Pic du Midi de Bigorre seen from its foot, over its own slope")]
    public async System.Threading.Tasks.Task PicDuMidiOverItsOwnSlope()
    {
        var request = new PanoramaRequest { Latitude = 42.92942, Longitude = 0.18011, Azimuth = 313.2, Fov = 90, MaxDistanceKm = 100, Width = 1620 };
        IReadOnlyList<PeakCandidate> candidates =
        [
            new("Pic du Midi de Bigorre", 42.936773, 0.14161, 2877),
            new("Pène Blanque", 42.935768, 0.129776, 2714),
            new("la Picarde", 42.92924, 0.156748, 2281),
        ];

        var result = await _panorama.RenderAsync(request, _ => candidates);
        // its convex south face, rising steadily to the top, rises just above the summit point: the top seen is
        // labelled, on the skyline
        var pk = result.Peaks.Single(p => p.Name == "Pic du Midi de Bigorre");
        Assert.True(pk.Visible);
        Assert.Equal(result.Projection.YOf(result.SkylineAngles[(int)pk.X]), pk.Y, 0);
        Assert.False(result.Peaks.Single(p => p.Name == "Pène Blanque").Visible); // behind Pic du Midi, from here
    }
}
