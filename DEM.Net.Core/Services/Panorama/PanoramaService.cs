using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DEM.Net.Core.Imagery;
using DEM.Net.Core.Services.Imagery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace DEM.Net.Core.Panorama;

/// <summary>The panorama would need more tiles than allowed.</summary>
public sealed class PanoramaTooLargeException(string message) : Exception(message);

/// <summary>
/// Renders panoramas from Mapterhorn terrain tiles, optionally coloured with imagery tiles, or from a bathymetry
/// GeoTIFF (<see cref="PanoramaRequest.BathymetryDataSet"/>) read into tiles of the same kind. Decoded tiles are kept
/// in the <see cref="TileMemoryCache"/>, so moving the view around the same area only renders.
/// </summary>
public sealed class PanoramaService(RasterService rasterService, ImageryService imageryService, ImageryCache imageryCache,
    TileMemoryCache cache, ILogger<PanoramaService>? logger = null)
{
    /// <summary>Terrain tiles one panorama may read (a 360° view to 200 km needs about 100).</summary>
    public static int MaxTerrainTiles { get; set; } = 400;

    /// <summary>Imagery tiles one panorama may read; the imagery gets coarser until it fits.</summary>
    public static int MaxImageryTiles { get; set; } = 600;

    /// <summary>Same, for a <see cref="PanoramaRequest.HighQuality"/> render (twice as fine imagery: about four times the tiles).</summary>
    public static int MaxHighQualityImageryTiles { get; set; } = 1200;

    private static readonly TimeSpan TileCacheDuration = TimeSpan.FromMinutes(30);
    private const int MaxTerrainDownloads = 4;

    private readonly ILogger<PanoramaService> _logger = logger ?? NullLogger<PanoramaService>.Instance;

    /// <param name="request">The view</param>
    /// <param name="findPeaks">Finds the summits to place; run on the thread pool while the tiles load. Null for none</param>
    /// <param name="findBuildings">Finds the 3D buildings to draw, when <see cref="PanoramaRequest.Buildings"/> is set; run on the
    /// thread pool while the tiles load. Null for none</param>
    /// <param name="cancellationToken">Cancels the render</param>
    /// <exception cref="ArgumentException">Invalid request</exception>
    /// <exception cref="PanoramaTooLargeException">Too many tiles</exception>
    public async Task<PanoramaResult> RenderAsync(PanoramaRequest request, Func<CancellationToken, IReadOnlyList<PeakCandidate>>? findPeaks = null,
        Func<CancellationToken, IReadOnlyList<PanoramaBuilding>>? findBuildings = null, CancellationToken cancellationToken = default)
    {
        string? error = request.Validate();
        if (error != null) throw new ArgumentException(error, nameof(request));

        var timings = new PanoramaTimings();
        var sw = Stopwatch.StartNew();
        var lod = new PanoramaLod(request);

        bool bathymetry = request.BathymetryDataSet != null;
        // the summits and places are land names: not placed on a sea floor view
        var peaksTask = findPeaks != null && !bathymetry
            ? Task.Run(() => findPeaks(cancellationToken), cancellationToken)
            : Task.FromResult<IReadOnlyList<PeakCandidate>>([]);
        var buildingsTask = findBuildings != null && request.Buildings
            ? Task.Run(() =>
            {
                var watch = Stopwatch.StartNew();
                var found = findBuildings(cancellationToken);
                timings.BuildingsFetchMs = watch.ElapsedMilliseconds;
                return found;
            }, cancellationToken)
            : Task.FromResult<IReadOnlyList<PanoramaBuilding>>([]);
        var terrainTask = LoadTerrainAsync(request, lod, cancellationToken);
        var imageryTask = request.Imagery != null ? LoadImageryAsync(request, lod, cancellationToken) : Task.FromResult<ImageryTileSet?>(null);
        var terrain = await terrainTask.ConfigureAwait(false);
        var imagery = await imageryTask.ConfigureAwait(false);
        timings.TerrainTiles = terrain.Count;
        timings.ImageryTiles = imagery?.Count ?? 0;
        timings.TilesMs = sw.ElapsedMilliseconds;

        sw.Restart();
        var (u0, v0) = PanoramaRenderer.ToWorld(request.Latitude, request.Longitude);
        float ground, eye;
        if (bathymetry)
        {
            // the tiles hold exaggerated heights; the observer height is not exaggerated
            float zf = (float)request.VerticalExaggeration;
            float sampled = terrain.TrySample(u0, v0, lod.MaxZoom, out var s) ? s.Elevation : 0;
            ground = sampled / zf;
            eye = sampled + (float)request.ObserverHeight;
        }
        else
        {
            ground = terrain.TrySample(u0, v0, lod.MaxZoom, out var s) ? Math.Max(0, s.Elevation) : 0;
            eye = ground + (float)request.ObserverHeight;
        }

        var buildings = await buildingsTask.ConfigureAwait(false);
        var renderer = new PanoramaRenderer(request, lod, terrain, imagery, eye);
        var output = renderer.Render(buildings, cancellationToken);
        timings.RenderMs = sw.ElapsedMilliseconds;
        timings.BuildingsMs = output.BuildingsMs;
        timings.Buildings = output.Buildings;

        // the image is encoded while the summits arrive and are placed: both only read the output
        sw.Restart();
        var encoding = Task.Run(() =>
        {
            var encodeWatch = Stopwatch.StartNew();
            byte[] bytes = Encode(output.Pixels, output.Projection.Width, output.Projection.Height, request);
            timings.EncodeMs = encodeWatch.ElapsedMilliseconds;
            return bytes;
        }, cancellationToken);
        var candidates = await peaksTask.ConfigureAwait(false);
        var placed = renderer.PlacePeaks(candidates, output);
        timings.PeaksMs = sw.ElapsedMilliseconds;
        byte[] image = await encoding.ConfigureAwait(false);

        _logger.LogInformation("Panorama {Width}x{Height} at {Lat:F5},{Lon:F5} az {Azimuth:F1} fov {Fov:F0} to {Distance:F0} km{Quality}{Source}: {Timings}",
            output.Projection.Width, output.Projection.Height, request.Latitude, request.Longitude, request.Azimuth, request.Fov,
            request.MaxDistanceKm, request.Draft ? " (draft)" : request.HighQuality ? " (high quality)" : "",
            bathymetry ? $" ({request.BathymetryDataSet!.Name}, ×{request.VerticalExaggeration:0.#}, sea {request.SeaOpacity:0.##})" : "", timings);

        return new PanoramaResult
        {
            Image = image,
            ImageMimeType = "image/jpeg",
            Projection = output.Projection,
            GroundElevation = ground,
            EyeElevation = ground + (float)request.ObserverHeight,
            SkylineAngles = output.SkylineAngles,
            SkylineDistances = output.SkylineDistances,
            Peaks = placed,
            Timings = timings,
        };
    }

    private static byte[] Encode(byte[] rgb, int width, int height, PanoramaRequest request)
    {
        using var image = Image.LoadPixelData<Rgb24>(rgb, width, height);
        using var ms = new MemoryStream();
        image.SaveAsJpeg(ms, new JpegEncoder { Quality = request.Draft ? 75 : request.HighQuality ? 93 : 88 });
        return ms.ToArray();
    }

    //=======================
    // Terrain
    //
    internal async Task<TerrainTileSet> LoadTerrainAsync(PanoramaRequest request, PanoramaLod lod, CancellationToken cancellationToken)
    {
        var keys = PanoramaTileEnumerator.Tiles(request, lod.Distances, lod.TerrainZooms, PanoramaLod.TerrainTileSize);
        // the viewpoint's own elevation is read at the finest zoom
        var (px, py) = PanoramaGeometry.ToGlobalPixel(request.Latitude, request.Longitude, lod.MaxZoom, PanoramaLod.TerrainTileSize);
        PanoramaTileEnumerator.Add(keys, lod.MaxZoom, px, py, PanoramaLod.TerrainTileSize);

        if (keys.Count > MaxTerrainTiles)
            throw new PanoramaTooLargeException($"This view needs {keys.Count} terrain tiles (maximum {MaxTerrainTiles}): reduce the distance or the field of view.");

        // decoding and shading are CPU work: every core; only the downloads share MaxTerrainDownloads
        var tiles = new ConcurrentDictionary<TileKey, TerrainTile>();
        if (request.BathymetryDataSet is { } dataSet)
        {
            string filePath = await GetBathymetryFileAsync(dataSet, cancellationToken).ConfigureAwait(false);
            await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
                (key, ct) =>
                {
                    tiles[key] = GetBathymetryTile(dataSet, filePath, key, request.VerticalExaggeration);
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
            return new TerrainTileSet(tiles);
        }

        using var downloads = new SemaphoreSlim(MaxTerrainDownloads);
        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken },
            async (key, ct) => tiles[key] = await GetTerrainTileAsync(key, downloads, ct).ConfigureAwait(false)).ConfigureAwait(false);
        return new TerrainTileSet(tiles);
    }

    /// <summary>The dataset's single GeoTIFF, which must be on disk (a local file system dataset is not downloaded).</summary>
    private async Task<string> GetBathymetryFileAsync(DEMDataSet dataSet, CancellationToken cancellationToken)
    {
        var reports = await rasterService.GenerateReportAsync(dataSet, null, cancellationToken).ConfigureAwait(false);
        var file = reports.FirstOrDefault(r => r.IsExistingLocally)
            ?? throw new FileNotFoundException($"The {dataSet.Name} file is not in {rasterService.GetLocalDEMPath(dataSet)}.");
        return file.LocalName;
    }

    /// <summary>
    /// A bathymetry tile, its heights multiplied by the exaggeration so that its shading matches the relief drawn. The
    /// heights read from the file are cached apart: changing the exaggeration only shades again.
    /// </summary>
    private TerrainTile GetBathymetryTile(DEMDataSet dataSet, string filePath, TileKey key, double exaggeration)
    {
        string cacheKey = FormattableString.Invariant($"panorama-bathymetry:{dataSet.Name}:{exaggeration:0.###}:{key}");
        if (cache.TryGetValue(cacheKey, out TerrainTile? cached) && cached != null)
            return cached;

        string heightsKey = $"panorama-bathymetry-heights:{dataSet.Name}:{key}";
        if (!cache.TryGetValue(heightsKey, out float[]? raw) || raw == null)
        {
            raw = PanoramaBathymetry.ReadTile(filePath, dataSet.FileFormat, key, PanoramaLod.TerrainTileSize);
            cache.Set(heightsKey, raw, raw.Length * sizeof(float), TileCacheDuration);
        }

        float[] heights = raw;
        if (exaggeration != 1)
        {
            heights = new float[raw.Length];
            float zf = (float)exaggeration;
            for (int i = 0; i < raw.Length; i++) heights[i] = raw[i] * zf;
        }
        var tile = new TerrainTile(key, heights, PanoramaLod.TerrainTileSize);
        cache.Set(cacheKey, tile, tile.SizeBytes, TileCacheDuration);
        return tile;
    }

    private async Task<TerrainTile> GetTerrainTileAsync(TileKey key, SemaphoreSlim downloads, CancellationToken cancellationToken)
    {
        string cacheKey = "panorama-terrain:" + key;
        if (cache.TryGetValue(cacheKey, out TerrainTile? cached) && cached != null)
            return cached;

        // Same files as the other Mapterhorn requests: downloaded once, resampled from a lower zoom where missing
        var dataSet = DEMDataSet.GetMapterhorn(key.Z);
        var bounds = WebMercatorTiles.TileBounds(key.Z, key.X, key.Y);
        var inside = new BoundingBox(bounds.xMin + 1, bounds.xMax - 1, bounds.yMin + 1, bounds.yMax - 1) { SRID = Reprojection.SRID_PROJECTED_MERCATOR };
        var report = (await rasterService.GenerateReportAsync(dataSet, inside, cancellationToken).ConfigureAwait(false)).Single();
        if (!File.Exists(report.LocalName))
        {
            await downloads.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await rasterService.DownloadRasterFileAsync(report, dataSet, cancellationToken).ConfigureAwait(false); }
            finally { downloads.Release(); }
        }

        byte[] bytes = await File.ReadAllBytesAsync(report.LocalName, cancellationToken).ConfigureAwait(false);
        float[] heights = TerrariumFile.Decode(bytes, out int size);
        if (size != PanoramaLod.TerrainTileSize)
            throw new InvalidDataException($"Terrain tile {key} is {size} px, expected {PanoramaLod.TerrainTileSize}.");
        for (int i = 0; i < heights.Length; i++)
        {
            if (heights[i] < -12000 || heights[i] > 9000) heights[i] = 0; // no data
        }

        var tile = new TerrainTile(key, heights, size);
        cache.Set(cacheKey, tile, tile.SizeBytes, TileCacheDuration);
        return tile;
    }

    //=======================
    // Imagery
    //
    private async Task<ImageryTileSet?> LoadImageryAsync(PanoramaRequest request, PanoramaLod lod, CancellationToken cancellationToken)
    {
        var provider = request.Imagery!;
        int maxTiles = request.HighQuality ? MaxHighQualityImageryTiles : MaxImageryTiles;
        HashSet<TileKey> keys = PanoramaTileEnumerator.Tiles(request, lod.Distances, lod.ImageryZooms!, provider.TileSize);
        // high quality: the foreground keeps its detail for the first attempts, the distance gets coarser
        int attempts = request.HighQuality ? 6 : 4;
        for (int attempt = 0; keys.Count > maxTiles && attempt < attempts; attempt++)
        {
            lod.CoarsenImagery(request.HighQuality && attempt < 4 ? PanoramaLod.HighQualityNearField : 0);
            keys = PanoramaTileEnumerator.Tiles(request, lod.Distances, lod.ImageryZooms!, provider.TileSize);
        }
        if (keys.Count > maxTiles)
            throw new PanoramaTooLargeException($"This view needs {keys.Count} imagery tiles (maximum {maxTiles}): reduce the distance, the field of view or the imagery quality.");

        var tiles = new ConcurrentDictionary<TileKey, ImageryTile>();
        int failed = 0;
        // decoding is CPU work: every core; downloads are limited per host by ImageryCache's TileDownloadThrottle
        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(provider.MaxDegreeOfParallelism, Environment.ProcessorCount), CancellationToken = cancellationToken },
            async (key, ct) =>
            {
                var tile = await GetImageryTileAsync(provider, key, ct).ConfigureAwait(false);
                if (tile != null) tiles[key] = tile;
                else Interlocked.Increment(ref failed);
            }).ConfigureAwait(false);

        if (failed > 0)
            _logger.LogWarning("Panorama: {Failed}/{Count} {Provider} tiles missing, shaded relief used there", failed, keys.Count, provider.Name);
        return new ImageryTileSet(tiles, provider.TileSize, bilinear: request.HighQuality);
    }

    private async Task<ImageryTile?> GetImageryTileAsync(ImageryProvider provider, TileKey key, CancellationToken cancellationToken)
    {
        string cacheKey = $"panorama-imagery:{provider.Name}:{key}";
        if (cache.TryGetValue(cacheKey, out ImageryTile? cached) && cached != null)
            return cached;

        byte[] bytes;
        try
        {
            bytes = await FetchImageryAsync(provider, key, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest && provider.FallbackProvider is { } fallback)
        {
            try { bytes = await FetchImageryAsync(fallback, key, cancellationToken).ConfigureAwait(false); }
            // InvalidOperationException: the fallback needs a token that is not configured
            catch (Exception fallbackEx) when (fallbackEx is HttpRequestException or InvalidOperationException)
            {
                _logger.LogDebug(fallbackEx, "Panorama: imagery tile {Key} unavailable from {Provider} and its fallback", key, provider.Name);
                return null;
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Panorama: imagery tile {Key} unavailable", key);
            return null;
        }

        ImageryTile tile;
        try
        {
            using var image = Image.Load<Rgb24>(SafeImageDecoding.Options, bytes);
            if (image.Width != image.Height) return null;
            var pixels = new Rgb24[image.Width * image.Height];
            image.CopyPixelDataTo(pixels);
            tile = new ImageryTile(key, MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray(), image.Width);
        }
        catch (Exception ex) when (ex is ImageFormatException or InvalidImageContentException)
        {
            _logger.LogDebug(ex, "Panorama: imagery tile {Key} could not be decoded", key);
            return null;
        }

        cache.Set(cacheKey, tile, tile.SizeBytes, TileCacheDuration);
        return tile;
    }

    private Task<byte[]> FetchImageryAsync(ImageryProvider provider, TileKey key, CancellationToken cancellationToken)
    {
        if (provider is ITileGenerator generator)
            return Task.FromResult(generator.GenerateTile(key.X, key.Y, key.Z));
        var uri = imageryService.BuildUri(provider, key.X, key.Y, key.Z);
        return imageryCache.GetTileAsync(uri, provider, new MapTileInfo(key.X, key.Y, key.Z, provider.TileSize), cancellationToken);
    }
}
