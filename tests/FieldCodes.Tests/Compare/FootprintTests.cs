using System;
using System.Collections.Generic;
using System.Linq;
using FieldCodes.Compare;

namespace FieldCodes.Tests;

/// <summary>
/// Footprint matching for corner-surveyed structures (vaults etc.) represented by a single
/// consultant point/block. These prove the geometry and grouping without Civil 3D: polygon
/// centroid (rotation-independent, never a bounding box), point-in-polygon, perimeter distance,
/// convex-hull footprints, grouping from linework and from corner points, ambiguity flagging,
/// and the consultant-point match test.
/// </summary>
public sealed class FootprintTests
{
    private static CompareFeature Pt(string handle, string cat, double x, double y) => new CompareFeature
    {
        Kind = FeatureKind.Point, Handle = handle, Position = new CPoint(x, y),
        Class = new FeatureClass { Category = cat }
    };

    private static CompareFeature Loop(string handle, string cat, params CPoint[] verts) => new CompareFeature
    {
        Kind = FeatureKind.Line, Handle = handle, Closed = true, Vertices = verts.ToList(),
        Class = new FeatureClass { Category = cat }
    };

    private static CompareFeature[] Quad(string cat, string prefix, double x, double y, double w, double h) => new[]
    {
        Pt(prefix + "1", cat, x, y), Pt(prefix + "2", cat, x + w, y),
        Pt(prefix + "3", cat, x + w, y + h), Pt(prefix + "4", cat, x, y + h)
    };

    // ---------------------------------------------------------------- geometry

    [Fact]
    public void PolygonCentroidIsAreaWeightedNotTheBoundingBox()
    {
        // Right triangle (0,0),(6,0),(0,3): true centroid (2,1); bbox centre would be (3,1.5).
        var tri = new List<CPoint> { new(0, 0), new(6, 0), new(0, 3) };
        var c = Geometry2.PolygonCentroid(tri);
        Assert.True(Math.Abs(c.X - 2.0) < 1e-9 && Math.Abs(c.Y - 1.0) < 1e-9);
    }

    [Fact]
    public void PolygonCentroidIsRotationIndependent()
    {
        // 10x6 rectangle centred at (100,100), rotated 30 degrees -> centroid still (100,100).
        const double cx = 100, cy = 100, ang = 30 * Math.PI / 180;
        CPoint R(double dx, double dy) =>
            new(cx + dx * Math.Cos(ang) - dy * Math.Sin(ang), cy + dx * Math.Sin(ang) + dy * Math.Cos(ang));
        var rect = new List<CPoint> { R(-5, -3), R(5, -3), R(5, 3), R(-5, 3) };
        var c = Geometry2.PolygonCentroid(rect);
        Assert.True(Math.Abs(c.X - 100) < 1e-6 && Math.Abs(c.Y - 100) < 1e-6);
    }

    [Fact]
    public void PointInPolygonAndPerimeterDistance()
    {
        var sq = new List<CPoint> { new(0, 0), new(4, 0), new(4, 4), new(0, 4) };
        Assert.True(Geometry2.PointInPolygon(new CPoint(2, 2), sq));
        Assert.False(Geometry2.PointInPolygon(new CPoint(5, 2), sq));
        Assert.Equal(1.0, Geometry2.DistanceToPolygonPerimeter(new CPoint(5, 2), sq), 6);
        Assert.Equal(0.0, Geometry2.DistanceToPolygonPerimeter(new CPoint(4, 2), sq), 6);
    }

    [Fact]
    public void ConvexHullDropsInteriorPoints()
    {
        var hull = Geometry2.ConvexHull(new List<CPoint>
        {
            new(0, 0), new(4, 0), new(4, 4), new(0, 4), new(2, 2) // interior point excluded
        });
        Assert.Equal(4, hull.Count);
    }

    // ---------------------------------------------------------------- grouping

    [Fact]
    public void ClosedLineworkBecomesOneCleanGroupAndAbsorbsCoincidentCorners()
    {
        var ring = new[] { new CPoint(0, 0), new CPoint(4, 0), new CPoint(4, 2), new CPoint(0, 2) };
        var line = Loop("L1", "VAULT", ring);
        var corner = Pt("P1", "VAULT", 0, 0); // coincident with a ring vertex
        var g = Assert.Single(FootprintGrouping.Build(new[] { line, corner }, new CompareProfile()));
        Assert.Equal(FootprintSource.Linework, g.Source);
        Assert.Equal(FootprintQuality.Clean, g.Quality);
        Assert.Contains("L1", g.MemberHandles);
        Assert.Contains("P1", g.MemberHandles);
        Assert.True(Math.Abs(g.Centroid.X - 2) < 1e-6 && Math.Abs(g.Centroid.Y - 1) < 1e-6);
    }

    [Fact]
    public void FourCornerPointsBecomeOneCleanFootprint()
    {
        var g = Assert.Single(FootprintGrouping.Build(Quad("VAULT", "c", 0, 0, 4, 2), new CompareProfile()));
        Assert.Equal(FootprintSource.Corners, g.Source);
        Assert.Equal(FootprintQuality.Clean, g.Quality);
        Assert.Equal(4, g.MemberHandles.Count);
        Assert.True(Math.Abs(g.Centroid.X - 2) < 1e-6 && Math.Abs(g.Centroid.Y - 1) < 1e-6);
    }

    [Fact]
    public void TooFewCornersIsIncompleteNotSuppressed()
    {
        var g = Assert.Single(FootprintGrouping.Build(
            new[] { Pt("a", "VAULT", 0, 0), Pt("b", "VAULT", 1, 0) }, new CompareProfile()));
        Assert.Equal(FootprintQuality.Incomplete, g.Quality);
    }

    [Fact]
    public void TwoVaultsFarApartStaySeparateCleanGroups()
    {
        var pts = Quad("VAULT", "a", 0, 0, 4, 4).Concat(Quad("VAULT", "b", 40, 0, 4, 4));
        var gs = FootprintGrouping.Build(pts, new CompareProfile());
        Assert.Equal(2, gs.Count);
        Assert.All(gs, g => Assert.Equal(FootprintQuality.Clean, g.Quality));
    }

    [Fact]
    public void OverMergedCornersAreAmbiguousNotSuppressed()
    {
        // Two 4x4 quads whose nearest corners are 14 ft apart chain into one cluster spanning 22 ft
        // (> maxSizeFeet 20) -> flagged Ambiguous rather than grouped as one vault.
        var pts = Quad("VAULT", "a", 0, 0, 4, 4).Concat(Quad("VAULT", "b", 18, 0, 4, 4));
        var g = Assert.Single(FootprintGrouping.Build(pts, new CompareProfile()));
        Assert.Equal(FootprintQuality.Ambiguous, g.Quality);
    }

    [Fact]
    public void CornersOfDifferentCategoriesAreNeverGroupedTogether()
    {
        var pts = Quad("VAULT", "v", 0, 0, 4, 4).Concat(Quad("HANDHOLE", "h", 1, 1, 2, 2));
        var gs = FootprintGrouping.Build(pts, new CompareProfile());
        Assert.Equal(2, gs.Count);
        Assert.Contains(gs, g => g.Category == "VAULT");
        Assert.Contains(gs, g => g.Category == "HANDHOLE");
    }

    // ---------------------------------------------------------------- the match test

    [Fact]
    public void ConsultantPointMatchesInsideWithinPerimeterOrCentroid()
    {
        var ring = new List<CPoint> { new(0, 0), new(10, 0), new(10, 6), new(0, 6) };
        var g = new FootprintGroup { Polygon = ring, Centroid = Geometry2.PolygonCentroid(ring) };
        Assert.True(g.MatchesPoint(new CPoint(5, 3), 1.0, 2.0));     // inside the footprint
        Assert.True(g.MatchesPoint(new CPoint(10.5, 3), 1.0, 2.0));  // 0.5 ft outside, within perimeter tol
        Assert.False(g.MatchesPoint(new CPoint(20, 3), 1.0, 2.0));   // far outside both tolerances
    }
}
