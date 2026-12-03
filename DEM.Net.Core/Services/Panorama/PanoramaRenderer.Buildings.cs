using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DEM.Net.Core.Panorama;

/// <summary>
/// 3D buildings: triangle meshes rasterized over the terrain once it is drawn, tested against its depth buffer.
/// Vertices are projected exactly (distance, bearing, curvature and refraction); the projection is cylindrical, so
/// straight edges become curves: long triangles are split until they are a few pixels long.
/// </summary>
public sealed partial class PanoramaRenderer
{
    /// <summary>Triangles with a vertex nearer than this are not drawn (a wall at the observer's side), meters.</summary>
    internal const double BuildingNearDistance = 3;

    /// <summary>Triangles are split until their edges are at most this long on the image, pixels.</summary>
    private const double MaxBuildingEdgePixels = 12;

    /// <summary>Recursion limit of the splits.</summary>
    private const int MaxBuildingSplits = 24;

    private static readonly Rgb BuildingWall = new(226, 218, 202);
    private static readonly Rgb BuildingFlatRoof = new(170, 170, 164);
    private static readonly Rgb BuildingPitchedRoof = new(156, 98, 80);

    /// <summary>A building vertex: position, and where it is seen from the viewpoint.</summary>
    private readonly record struct BuildingVertex(double Lat, double Lon, double Elevation, double X, double Angle, double Distance);

    private sealed class PreparedBuilding(BuildingVertex[] vertices, int[] indices, Rgb[] colors, double topAngle)
    {
        public BuildingVertex[] Vertices { get; } = vertices;
        public int[] Indices { get; } = indices;
        /// <summary>Per triangle: lit, without the haze.</summary>
        public Rgb[] Colors { get; } = colors;
        /// <summary>Highest vertex in the frame, degrees (-∞ when none is).</summary>
        public double TopAngle { get; } = topAngle;
    }

    /// <summary>Width of a full turn, pixels.</summary>
    private double TurnPixels => 360d / _degPerPx;

    private BuildingVertex ProjectVertex(double lat, double lon, double elevation)
    {
        double d = PanoramaGeometry.Distance(_request.Latitude, _request.Longitude, lat, lon);
        double azimuth = PanoramaGeometry.Bearing(_request.Latitude, _request.Longitude, lat, lon);
        double x = PanoramaGeometry.NormalizeDegrees(azimuth - _azimuthStart) / _degPerPx;
        double angle = PanoramaGeometry.ElevationAngle(elevation, _eye, d, _request.Refraction);
        return new BuildingVertex(lat, lon, elevation, x, angle, d);
    }

    /// <summary><paramref name="x"/> moved by whole turns to within half a turn of <paramref name="reference"/>.</summary>
    private double Unwrap(double x, double reference)
    {
        double turn = TurnPixels;
        double dx = x - reference;
        if (dx > turn / 2) return x - turn;
        if (dx < -turn / 2) return x + turn;
        return x;
    }

    /// <summary>
    /// Seats the buildings on the terrain, projects their vertices and lights their triangles. Buildings beyond
    /// <see cref="PanoramaRequest.BuildingsMaxDistance"/>, outside the frame or smaller than half a pixel are dropped.
    /// </summary>
    private List<PreparedBuilding> PrepareBuildings(IReadOnlyList<PanoramaBuilding> buildings, CancellationToken cancellationToken)
    {
        var prepared = new PreparedBuilding?[buildings.Count];
        Parallel.For(0, buildings.Count, new ParallelOptions { CancellationToken = cancellationToken },
            i => prepared[i] = PrepareBuilding(buildings[i]));

        var list = new List<PreparedBuilding>(buildings.Count);
        foreach (var b in prepared)
            if (b != null) list.Add(b);
        return list;
    }

    private PreparedBuilding? PrepareBuilding(PanoramaBuilding building)
    {
        int n = building.Latitudes.Length;
        if (n < 3 || building.Longitudes.Length != n || building.Heights.Length != n
            || building.Indices.Length < 3 || building.Indices.Length % 3 != 0
            || (building.Colors != null && building.Colors.Length != n))
            return null;
        foreach (int index in building.Indices)
            if ((uint)index >= (uint)n) return null;

        // ground: the lowest panorama terrain under the vertices, sampled at the zoom the terrain is drawn with
        double maxDistance = _request.BuildingsMaxDistance;
        double nearest = double.PositiveInfinity;
        float ground = float.PositiveInfinity;
        object? hint = null;
        for (int i = 0; i < n; i++)
        {
            double lat = building.Latitudes[i], lon = building.Longitudes[i];
            double d = PanoramaGeometry.Distance(_request.Latitude, _request.Longitude, lat, lon);
            nearest = Math.Min(nearest, d);
            var (u, v) = ToWorld(lat, lon);
            if (_terrain.TrySample(u, v, _lod.TerrainZoomAt(d), ref hint, out var s))
                ground = Math.Min(ground, Math.Max(0, s.Elevation));
        }
        if (nearest > maxDistance || float.IsPositiveInfinity(ground)) return null;

        var vertices = new BuildingVertex[n];
        for (int i = 0; i < n; i++)
            vertices[i] = ProjectVertex(building.Latitudes[i], building.Longitudes[i], ground + building.Heights[i]);

        // extent on the image, around the first vertex
        double x0 = vertices[0].X;
        double minX = x0, maxX = x0, minAngle = double.PositiveInfinity, maxAngle = double.NegativeInfinity, topAngle = double.NegativeInfinity;
        foreach (var v in vertices)
        {
            double x = Unwrap(v.X, x0);
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minAngle = Math.Min(minAngle, v.Angle);
            maxAngle = Math.Max(maxAngle, v.Angle);
            if (v.X < _width && v.Distance >= BuildingNearDistance) topAngle = Math.Max(topAngle, v.Angle);
        }
        if (maxX - minX < 0.5 && (maxAngle - minAngle) / _degPerPx < 0.5) return null;
        if (!InFrame(minX, maxX)) return null;

        var colors = new Rgb[building.Indices.Length / 3];
        for (int t = 0; t < colors.Length; t++)
            colors[t] = LightTriangle(building, vertices, t, ground);

        return new PreparedBuilding(vertices, building.Indices, colors, topAngle);
    }

    /// <summary>A horizontal pixel range intersects the frame, a whole turn either way.</summary>
    private bool InFrame(double minX, double maxX)
    {
        double turn = TurnPixels;
        for (int k = -1; k <= 1; k++)
            if (maxX + k * turn >= 0 && minX + k * turn < _width) return true;
        return false;
    }

    private static double BuildingsTopAngle(List<PreparedBuilding> prepared)
    {
        double top = double.NegativeInfinity;
        foreach (var b in prepared) top = Math.Max(top, b.TopAngle);
        return top;
    }

    /// <summary>
    /// The triangle's colour (its own, or the default one for a wall, a flat or a pitched roof) lit by the sun of the
    /// shaded relief. Both faces are lit: the normal is turned toward the viewpoint.
    /// </summary>
    private Rgb LightTriangle(PanoramaBuilding building, BuildingVertex[] vertices, int t, float ground)
    {
        int ia = building.Indices[3 * t], ib = building.Indices[3 * t + 1], ic = building.Indices[3 * t + 2];
        // local east, north, up frame around vertex a, meters
        var a = vertices[ia];
        double metersPerDegree = PanoramaGeometry.EarthRadius * PanoramaGeometry.DegToRad;
        double cosLat = Math.Cos(a.Lat * PanoramaGeometry.DegToRad);
        (double e, double n, double u) Local(double lat, double lon, double elevation)
            => ((lon - a.Lon) * cosLat * metersPerDegree, (lat - a.Lat) * metersPerDegree, elevation - a.Elevation);

        var b = Local(vertices[ib].Lat, vertices[ib].Lon, vertices[ib].Elevation);
        var c = Local(vertices[ic].Lat, vertices[ic].Lon, vertices[ic].Elevation);
        double ne = b.n * c.u - b.u * c.n, nn = b.u * c.e - b.e * c.u, nu = b.e * c.n - b.n * c.e;
        double length = Math.Sqrt(ne * ne + nn * nn + nu * nu);
        if (length < 1e-12) { ne = 0; nn = 0; nu = 1; }
        else { ne /= length; nn /= length; nu /= length; }

        var eye = Local(_request.Latitude, _request.Longitude, _eye);
        if (ne * eye.e + nn * eye.n + nu * eye.u < 0) { ne = -ne; nn = -nn; nu = -nu; }

        Rgb color;
        if (building.Colors != null)
        {
            uint rgb = building.Colors[ia];
            color = new Rgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }
        else color = Math.Abs(nu) > 0.97 ? BuildingFlatRoof : Math.Abs(nu) > 0.2 ? BuildingPitchedRoof : BuildingWall;

        double az = TerrainTile.SunAzimuth * PanoramaGeometry.DegToRad, el = TerrainTile.SunElevation * PanoramaGeometry.DegToRad;
        double lambert = ne * Math.Cos(el) * Math.Sin(az) + nn * Math.Cos(el) * Math.Cos(az) + nu * Math.Sin(el);
        return color.Scale(0.45 + 0.6 * Math.Max(0, lambert));
    }

    /// <summary>
    /// Rasterizes the buildings over the terrain. A building pixel replaces a terrain pixel unless the terrain is
    /// nearer by more than a small margin (wall bottoms reach a little below the drawn terrain), and another
    /// building's pixel only when it is nearer.
    /// </summary>
    /// <returns>The number of buildings with at least one pixel drawn</returns>
    private int DrawBuildings(PanoramaProjection projection, List<PreparedBuilding> buildings, byte[] pixels, float[] depth,
        CancellationToken cancellationToken)
    {
        var raster = new BuildingRaster(this, projection, pixels, depth);
        int drawn = 0;
        foreach (var building in buildings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            raster.Drawn = false;
            var v = building.Vertices;
            var indices = building.Indices;
            for (int t = 0; t < building.Colors.Length; t++)
            {
                var a = v[indices[3 * t]];
                var b = v[indices[3 * t + 1]];
                var c = v[indices[3 * t + 2]];
                if (a.Distance < BuildingNearDistance || b.Distance < BuildingNearDistance || c.Distance < BuildingNearDistance) continue;
                raster.Triangle(a, b, c, building.Colors[t], 0);
            }
            if (raster.Drawn) drawn++;
        }
        return drawn;
    }

    private sealed class BuildingRaster(PanoramaRenderer renderer, PanoramaProjection projection, byte[] pixels, float[] depth)
    {
        private readonly int _width = projection.Width, _height = projection.Height;
        /// <summary>Pixels already covered by a building.</summary>
        private readonly bool[] _building = new bool[depth.Length];

        public bool Drawn { get; set; }

        public void Triangle(in BuildingVertex a, in BuildingVertex b, in BuildingVertex c, Rgb color, int level)
        {
            double xa = a.X, xb = renderer.Unwrap(b.X, xa), xc = renderer.Unwrap(c.X, xa);
            double ya = projection.YOf(a.Angle), yb = projection.YOf(b.Angle), yc = projection.YOf(c.Angle);
            if (Math.Max(ya, Math.Max(yb, yc)) < 0 || Math.Min(ya, Math.Min(yb, yc)) >= _height
                || !renderer.InFrame(Math.Min(xa, Math.Min(xb, xc)), Math.Max(xa, Math.Max(xb, xc))))
                return;

            double ab = Length(xb - xa, yb - ya), bc = Length(xc - xb, yc - yb), ca = Length(xa - xc, ya - yc);
            double longest = Math.Max(ab, Math.Max(bc, ca));
            if (longest > MaxBuildingEdgePixels && level < MaxBuildingSplits)
            {
                // split the longest edge at its middle, projected again (edges are curves on the image)
                if (longest == ab) { var m = Middle(a, b); Triangle(a, m, c, color, level + 1); Triangle(m, b, c, color, level + 1); }
                else if (longest == bc) { var m = Middle(b, c); Triangle(a, b, m, color, level + 1); Triangle(a, m, c, color, level + 1); }
                else { var m = Middle(c, a); Triangle(a, b, m, color, level + 1); Triangle(m, b, c, color, level + 1); }
                return;
            }

            Rgb hazed = WithHaze(color, (a.Distance + b.Distance + c.Distance) / 3);
            double turn = renderer.TurnPixels;
            for (int k = -1; k <= 1; k++)
                Fill(xa + k * turn, ya, a.Distance, xb + k * turn, yb, b.Distance, xc + k * turn, yc, c.Distance, hazed);
        }

        private static double Length(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);

        private BuildingVertex Middle(in BuildingVertex p, in BuildingVertex q)
        {
            double lon = q.Lon;
            if (lon - p.Lon > 180) lon -= 360;
            else if (lon - p.Lon < -180) lon += 360;
            return renderer.ProjectVertex((p.Lat + q.Lat) / 2, PanoramaGeometry.NormalizeLongitude((p.Lon + lon) / 2), (p.Elevation + q.Elevation) / 2);
        }

        private void Fill(double xa, double ya, double da, double xb, double yb, double db, double xc, double yc, double dc, Rgb color)
        {
            double minX = Math.Min(xa, Math.Min(xb, xc)), maxX = Math.Max(xa, Math.Max(xb, xc));
            double minY = Math.Min(ya, Math.Min(yb, yc)), maxY = Math.Max(ya, Math.Max(yb, yc));
            if (maxX < 0 || minX >= _width || maxY < 0 || minY >= _height) return;

            double area = (xb - xa) * (yc - ya) - (yb - ya) * (xc - xa);
            int x0 = Math.Max(0, (int)Math.Floor(minX)), x1 = Math.Min(_width - 1, (int)Math.Ceiling(maxX));
            int y0 = Math.Max(0, (int)Math.Floor(minY)), y1 = Math.Min(_height - 1, (int)Math.Ceiling(maxY));

            bool covered = false;
            if (Math.Abs(area) > 1e-9)
            {
                double inv = 1 / area;
                for (int y = y0; y <= y1; y++)
                {
                    double py = y + 0.5;
                    for (int x = x0; x <= x1; x++)
                    {
                        double px = x + 0.5;
                        // barycentric weights of a, b, c
                        double wa = ((xb - px) * (yc - py) - (yb - py) * (xc - px)) * inv;
                        double wb = ((xc - px) * (ya - py) - (yc - py) * (xa - px)) * inv;
                        double wc = 1 - wa - wb;
                        if (wa < -1e-7 || wb < -1e-7 || wc < -1e-7) continue;
                        covered = true;
                        Plot(x, y, wa * da + wb * db + wc * dc, color);
                    }
                }
            }

            // smaller than a pixel, or seen edge on: still one pixel, so distant buildings do not vanish
            if (!covered && Math.Abs(area) < 1)
            {
                int x = (int)Math.Floor((xa + xb + xc) / 3), y = (int)Math.Floor((ya + yb + yc) / 3);
                if (x >= 0 && x < _width && y >= 0 && y < _height)
                    Plot(x, y, (da + db + dc) / 3, color);
            }
        }

        private void Plot(int x, int y, double d, Rgb color)
        {
            int p = y * _width + x;
            float current = depth[p];
            bool nearer = _building[p]
                ? d < current
                : d < current + Math.Max(2, 0.003 * d);
            if (!nearer) return;

            depth[p] = (float)d;
            _building[p] = true;
            pixels[p * 3] = color.R;
            pixels[p * 3 + 1] = color.G;
            pixels[p * 3 + 2] = color.B;
            Drawn = true;
        }
    }
}
