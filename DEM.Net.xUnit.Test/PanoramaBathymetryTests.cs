using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DEM.Net.Core;
using DEM.Net.Core.Configuration;
using DEM.Net.Core.Panorama;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DEM.Net.Test;

/// <summary>Sea floor panoramas: the renderer on synthetic terrain (no file), no clamping at 0 m, the sea plane.</summary>
public class PanoramaBathymetryTests
{
    private const double Lat0 = 36.0, Lon0 = -4.6;

    /// <summary>A sea floor at -3000 m with cone shaped seamounts.</summary>
    private sealed class SeaFloorTerrain(params (double lat, double lon, double height, double radius)[] cones) : IPanoramaTerrain
    {
        public const float Floor = -3000;

        public bool TrySample(double u, double v, int zoom, out TerrainSample sample)
        {
            double lon = u * 360 - 180;
            double lat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * v))) * PanoramaGeometry.RadToDeg;
            double h = Floor;
            foreach (var c in cones)
            {
                double d = PanoramaGeometry.Distance(lat, lon, c.lat, c.lon);
                h = Math.Max(h, Floor + c.height * Math.Max(0, 1 - d / c.radius));
            }
            sample = new TerrainSample { Elevation = (float)h, Shade = 0.7f, Slope = 10 };
            return true;
        }
    }

    private static (double lat, double lon) At(double azimuth, double km) => PanoramaGeometry.Destination(Lat0, Lon0, azimuth, km * 1000);

    private static PanoramaRequest SeaRequest(double sea = 0, double fov = 90) => new()
    {
        Latitude = Lat0, Longitude = Lon0, Azimuth = 0, Fov = fov, Width = 900, MaxDistanceKm = 60,
        BathymetryDataSet = DEMDataSet.GEBCO_2026, SeaOpacity = sea,
    };

    private static (byte r, byte g, byte b) Pixel(PanoramaRenderer.Output output, int x, int y)
    {
        int p = (y * output.Projection.Width + x) * 3;
        return (output.Pixels[p], output.Pixels[p + 1], output.Pixels[p + 2]);
    }

    [Fact(DisplayName = "Bathymetry validation: exaggeration and sea only with a bathymetry dataset, no imagery nor buildings")]
    public void Validation()
    {
        Assert.Null(SeaRequest(0.4).Validate());
        Assert.Null(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, BathymetryDataSet = DEMDataSet.GEBCO_2026, VerticalExaggeration = 20 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, BathymetryDataSet = DEMDataSet.GEBCO_2026, VerticalExaggeration = 21 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, BathymetryDataSet = DEMDataSet.GEBCO_2026, VerticalExaggeration = 0.5 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, VerticalExaggeration = 2 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, BathymetryDataSet = DEMDataSet.GEBCO_2026, SeaOpacity = 1.1 }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, BathymetryDataSet = DEMDataSet.GEBCO_2026, Buildings = true }.Validate());
        Assert.NotNull(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, BathymetryDataSet = DEMDataSet.GEBCO_2019 }.Validate()); // netCDF
    }

    [Fact(DisplayName = "Bathymetry zooms: GEBCO resolution at most")]
    public void Lod()
    {
        var lod = new PanoramaLod(SeaRequest());
        Assert.Equal(PanoramaLod.BathymetryMaxZoom, lod.MaxZoom);
        Assert.All(lod.TerrainZooms, z => Assert.InRange(z, PanoramaLod.BathymetryMinZoom, PanoramaLod.BathymetryMaxZoom));
        Assert.Equal(PanoramaLod.TerrainMaxZoom, new PanoramaLod(new PanoramaRequest { Latitude = Lat0, Longitude = Lon0 }).MaxZoom);
    }

    [Fact(DisplayName = "A seamount below the sea is drawn from the sea floor; Mapterhorn terrain keeps the flat sea")]
    public void SeamountIsSeen()
    {
        var mount = At(0, 20);
        var terrain = new SeaFloorTerrain((mount.lat, mount.lon, 2500, 8000)); // top at -500 m
        float eye = SeaFloorTerrain.Floor + 50;

        var sea = SeaRequest();
        var output = new PanoramaRenderer(sea, new PanoramaLod(sea), terrain, null, eye).Render();
        int centre = output.Projection.Width / 2, edge = 10;
        // the skyline rises over the seamount: about atan(2450 / 20000) = 7°
        Assert.InRange(output.SkylineAngles[centre], 5, 8);
        Assert.True(output.SkylineAngles[centre] > output.SkylineAngles[edge] + 4);

        // the same terrain without bathymetry is clamped to the sea level: nothing rises
        var land = new PanoramaRequest { Latitude = Lat0, Longitude = Lon0, Azimuth = 0, Fov = 90, Width = 900, MaxDistanceKm = 60 };
        var flat = new PanoramaRenderer(land, new PanoramaLod(land), terrain, null, 2).Render();
        Assert.True(flat.SkylineAngles[centre] < 0.1);
    }

    [Fact(DisplayName = "Water path: the length of the line of sight below the surface")]
    public void WaterPath()
    {
        var terrain = new SeaFloorTerrain();
        var request = SeaRequest(1);
        var under = new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, -1000);
        // level ray 1000 m deep: under water all the way to 10 km
        Assert.Equal(10_000, under.WaterPath(0, 10_000), 3);
        // rising 1 in 2: leaves the water after about 1000 / 0.5 = 2 km (a little less: the surface curves down)
        Assert.InRange(under.WaterPath(0.5, 10_000), 1999, 2000);

        var above = new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, 100);
        // from 100 m above the sea, looking 1 % down: the ray enters the water near 100 / 0.01 = 10 km
        double path = above.WaterPath(-0.01, 30_000);
        Assert.InRange(path, 30_000 - 11_000, 30_000 - 10_000);
        // looking up: never in the water
        Assert.Equal(0, above.WaterPath(0.01, 30_000));
    }

    [Fact(DisplayName = "Sea opacity tints the sea floor and, from under the surface, replaces the sky")]
    public void SeaPlane()
    {
        var mount = At(0, 20);
        var terrain = new SeaFloorTerrain((mount.lat, mount.lon, 2500, 8000));
        float eye = SeaFloorTerrain.Floor + 50;

        PanoramaRenderer.Output Render(double sea)
        {
            var request = SeaRequest(sea);
            return new PanoramaRenderer(request, new PanoramaLod(request), terrain, null, eye).Render();
        }

        var clear = Render(0);
        var opaque = Render(1);
        Assert.Equal(clear.Projection.Height, opaque.Projection.Height);
        int x = clear.Projection.Width / 2;

        // the top row is sky without a sea, the surface seen from below with one: bluer and darker than the sky
        var sky = Pixel(clear, x, 0);
        var surface = Pixel(opaque, x, 0);
        Assert.NotEqual(sky, surface);
        Assert.True(surface.r < sky.r);

        // the seamount 20 km away, through 20 km of water: more of the sea colour
        int y = (int)clear.Projection.YOf(3);
        Assert.False(float.IsPositiveInfinity(clear.Depth[y * clear.Projection.Width + x]));
        var floorClear = Pixel(clear, x, y);
        var floorSea = Pixel(opaque, x, y);
        Assert.NotEqual(floorClear, floorSea);
        Assert.True(floorSea.b - floorSea.r > floorClear.b - floorClear.r);
    }
}

/// <summary>
/// Bathymetry tiles and panoramas read from the GEBCO_2026 sample (Gibraltar, 7°W-4°W, 35°N-37°N) instead of the
/// 3.3 GB global grid.
/// </summary>
public sealed class PanoramaBathymetryFileTests : IDisposable
{
    private const string SampleFile = "GEBCO_2026_Gibraltar.tif";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "DEM.Net.Tests", Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;
    private readonly DEMDataSet _dataSet;
    private readonly string _file;

    public PanoramaBathymetryFileTests()
    {
        _dataSet = (DEMDataSet)DEMDataSet.GEBCO_2026.Clone();
        _dataSet.Name = "GEBCO-" + Guid.NewGuid().ToString("N"); // catalogs are cached by dataset name

        var services = new ServiceCollection()
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Warning))
            .AddDemNetCore();
        services.Configure<DEMNetOptions>(o => o.LocalDirectory = Path.Combine(_root, "data"));
        _services = services.BuildServiceProvider();
        var raster = _services.GetRequiredService<RasterService>();

        string dataSetDir = raster.GetLocalDEMPath(_dataSet);
        Directory.CreateDirectory(dataSetDir);
        _file = Path.Combine(dataSetDir, SampleFile);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "TestData", SampleFile), _file);
    }

    public void Dispose()
    {
        _services.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Theory(DisplayName = "Bathymetry tile pixels match the bilinear point elevation")]
    [InlineData(9, -4.50, 35.91)]   // Alboran Sea
    [InlineData(9, -5.34, 36.14)]   // Strait of Gibraltar
    [InlineData(8, -6.58, 35.33)]   // Atlantic, off Larache
    public async Task TilePixelsMatchPointElevation(int z, double lon, double lat)
    {
        const int size = PanoramaLod.TerrainTileSize;
        var (px, py) = PanoramaGeometry.ToGlobalPixel(lat, lon, z, size);
        var key = new TileKey(z, (int)(px / size), (int)(py / size));
        float[] heights = PanoramaBathymetry.ReadTile(_file, _dataSet.FileFormat, key, size);

        // the elevation at the centre of the tile pixel holding the point
        int c = (int)(px - key.X * size), r = (int)(py - key.Y * size);
        double world = (1L << z) * (double)size;
        double pixelLon = (key.X * size + c + 0.5) / world * 360 - 180;
        double pixelLat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * (key.Y * size + r + 0.5) / world))) * PanoramaGeometry.RadToDeg;
        var elevation = _services.GetRequiredService<ElevationService>();
        var point = Assert.Single((await elevation.GetPointsElevationAsync([new GeoPoint(pixelLat, pixelLon)], _dataSet))!);

        Assert.Equal(point.Elevation!.Value, heights[r * size + c], 1.0);
    }

    [Fact(DisplayName = "Coarse bathymetry tiles average the file cells")]
    public void CoarseTileAverages()
    {
        const int size = PanoramaLod.TerrainTileSize, z = 5;
        var (px, py) = PanoramaGeometry.ToGlobalPixel(35.9, -4.5, z, size);
        var key = new TileKey(z, (int)(px / size), (int)(py / size));
        float[] heights = PanoramaBathymetry.ReadTile(_file, _dataSet.FileFormat, key, size);
        int c = (int)(px - key.X * size), r = (int)(py - key.Y * size);
        // z5 pixels are about 2 km: the Alboran Sea floor stays deep, smoothly
        Assert.InRange(heights[r * size + c], -1600, -900);
    }

    [Fact(DisplayName = "Sea floor panorama from the GEBCO sample: real ground, exaggerated relief")]
    public async Task RenderFromFile()
    {
        var service = _services.GetRequiredService<PanoramaService>();
        PanoramaRequest Request(double zf) => new()
        {
            Latitude = 35.95, Longitude = -4.6, Azimuth = 270, Fov = 90, Width = 600, MaxDistanceKm = 40, ObserverHeight = 20,
            BathymetryDataSet = _dataSet, VerticalExaggeration = zf, SeaOpacity = 0.4,
        };

        var flat = await service.RenderAsync(Request(1), _ => [new PeakCandidate("Land", 36.6, -4.8, 500)]);
        var tall = await service.RenderAsync(Request(5));

        Assert.True(flat.GroundElevation < -500, $"Ground {flat.GroundElevation} m: the Alboran Sea floor");
        Assert.Equal(flat.GroundElevation, tall.GroundElevation, 0);
        Assert.Equal(flat.GroundElevation + 20, flat.EyeElevation, 3);
        Assert.Empty(flat.Peaks); // no land names on a sea floor view
        Assert.NotEmpty(flat.Image);

        // exaggerated relief rises higher in the frame
        double Max(float[] angles) => angles.Where(float.IsFinite).DefaultIfEmpty(float.NegativeInfinity).Max();
        Assert.True(Max(tall.SkylineAngles) > Max(flat.SkylineAngles));
    }
}
