using System;

namespace DEM.Net.Core.Panorama;

/// <summary>
/// Spherical earth geometry for panoramas: great circle destinations and bearings, the apparent drop of distant
/// terrain (earth curvature reduced by refraction) and Web Mercator helpers.
/// </summary>
public static class PanoramaGeometry
{
    /// <summary>Mean earth radius, meters.</summary>
    public const double EarthRadius = 6371008.8;

    public const double DegToRad = Math.PI / 180d;
    public const double RadToDeg = 180d / Math.PI;

    /// <summary>Angle in [0, 360).</summary>
    public static double NormalizeDegrees(double degrees)
    {
        double d = degrees % 360d;
        return d < 0 ? d + 360d : d;
    }

    /// <summary>
    /// How much lower a point at <paramref name="distance"/> appears because of the earth's curvature, reduced by
    /// atmospheric refraction: d² / 2R × (1 − k).
    /// </summary>
    public static double CurvatureDrop(double distance, double refraction)
        => distance * distance / (2d * EarthRadius) * (1d - refraction);

    /// <summary>Apparent elevation angle of a point, degrees.</summary>
    public static double ElevationAngle(double elevation, double eyeElevation, double distance, double refraction)
        => Math.Atan2(elevation - CurvatureDrop(distance, refraction) - eyeElevation, distance) * RadToDeg;

    /// <summary>Great circle destination, degrees.</summary>
    public static (double lat, double lon) Destination(double lat, double lon, double azimuth, double distance)
    {
        double φ1 = lat * DegToRad, λ1 = lon * DegToRad, θ = azimuth * DegToRad, δ = distance / EarthRadius;
        double sinφ1 = Math.Sin(φ1), cosφ1 = Math.Cos(φ1), sinδ = Math.Sin(δ), cosδ = Math.Cos(δ);
        double sinφ2 = sinφ1 * cosδ + cosφ1 * sinδ * Math.Cos(θ);
        double φ2 = Math.Asin(sinφ2);
        double λ2 = λ1 + Math.Atan2(Math.Sin(θ) * sinδ * cosφ1, cosδ - sinφ1 * sinφ2);
        return (φ2 * RadToDeg, NormalizeLongitude(λ2 * RadToDeg));
    }

    /// <summary>Great circle distance (haversine), meters.</summary>
    public static double Distance(double lat1, double lon1, double lat2, double lon2)
    {
        double φ1 = lat1 * DegToRad, φ2 = lat2 * DegToRad;
        double dφ = φ2 - φ1, dλ = (lon2 - lon1) * DegToRad;
        double a = Math.Sin(dφ / 2) * Math.Sin(dφ / 2) + Math.Cos(φ1) * Math.Cos(φ2) * Math.Sin(dλ / 2) * Math.Sin(dλ / 2);
        return 2d * EarthRadius * Math.Asin(Math.Min(1d, Math.Sqrt(a)));
    }

    /// <summary>Initial great circle bearing, degrees [0, 360).</summary>
    public static double Bearing(double lat1, double lon1, double lat2, double lon2)
    {
        double φ1 = lat1 * DegToRad, φ2 = lat2 * DegToRad, dλ = (lon2 - lon1) * DegToRad;
        double y = Math.Sin(dλ) * Math.Cos(φ2);
        double x = Math.Cos(φ1) * Math.Sin(φ2) - Math.Sin(φ1) * Math.Cos(φ2) * Math.Cos(dλ);
        return NormalizeDegrees(Math.Atan2(y, x) * RadToDeg);
    }

    public static double NormalizeLongitude(double lon)
    {
        double l = (lon + 180d) % 360d;
        return (l < 0 ? l + 360d : l) - 180d;
    }

    /// <summary>
    /// Web Mercator global pixel coordinates of a point at a zoom level (origin top-left, y down), in pixels of
    /// <paramref name="tileSize"/>: tile x = floor(px / tileSize).
    /// </summary>
    public static (double px, double py) ToGlobalPixel(double lat, double lon, int zoom, int tileSize)
    {
        double worldSize = (double)(1L << zoom) * tileSize;
        double x = (lon + 180d) / 360d * worldSize;
        double latRad = Math.Clamp(lat, -WebMercatorTiles.MaxLatitude, WebMercatorTiles.MaxLatitude) * DegToRad;
        double y = (1d - Math.Log(Math.Tan(latRad) + 1d / Math.Cos(latRad)) / Math.PI) / 2d * worldSize;
        return (x, y);
    }

    /// <summary>Ground size of a Web Mercator pixel at a latitude, meters.</summary>
    public static double GroundPixelSize(int zoom, int tileSize, double lat)
        => WebMercatorTiles.PixelSizeMeters(zoom, tileSize) * Math.Cos(lat * DegToRad);

    /// <summary>
    /// Highest zoom whose ground pixel is not finer than needed: the coarsest pyramid level with pixels of at most
    /// <paramref name="pixelMeters"/>, clamped to [minZoom, maxZoom].
    /// </summary>
    public static int ZoomForPixelSize(double pixelMeters, double lat, int tileSize, int minZoom, int maxZoom)
    {
        double equatorPixel = pixelMeters / Math.Max(0.01, Math.Cos(lat * DegToRad));
        // pixel(z) = 2·OriginShift / (tileSize · 2^z) <= equatorPixel
        double z = Math.Log2(2d * WebMercatorTiles.OriginShift / (tileSize * equatorPixel));
        return Math.Clamp((int)Math.Ceiling(z - 1e-9), minZoom, maxZoom);
    }
}
