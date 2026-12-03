using System;
using System.Collections.Generic;
using System.Linq;

namespace FieldCodes.Compare
{
    public enum FootprintSource { Linework, Corners }

    /// <summary>Clean: a reliable footprint. Incomplete: too few corners / no area. Ambiguous:
    /// the corners span more than one structure or cannot be grouped with confidence. Only Clean
    /// groups may be auto-matched; the rest are flagged for review and never auto-suppressed.</summary>
    public enum FootprintQuality { Clean, Incomplete, Ambiguous }

    /// <summary>A physical structure surveyed by its corners (and/or a closed footprint polyline)
    /// that a consultant may show as a single point or block. Built in memory only -- no geometry
    /// is ever drawn, and no permanent center point is created. MemberHandles are the survey
    /// entities that move together to nonplot when the structure is confirmed equivalent.</summary>
    public sealed class FootprintGroup
    {
        public string Category;
        public FootprintSource Source;
        public FootprintQuality Quality = FootprintQuality.Clean;
        public string PrimaryHandle;                            // representative survey handle (the linework, or a corner)
        public List<string> MemberHandles = new List<string>(); // all survey entities of this structure
        public List<CPoint> Polygon = new List<CPoint>();       // footprint ring (may be empty if only 1-2 corners)
        public CPoint Centroid;
        public string Note;                                     // why it is incomplete / ambiguous (for review)

        /// <summary>True when the consultant's single point/block represents this structure: it
        /// sits inside the footprint, within <paramref name="perimeterTol"/> of the perimeter, or
        /// within <paramref name="centroidTol"/> of the centroid.</summary>
        public bool MatchesPoint(CPoint p, double perimeterTol, double centroidTol)
        {
            if (Polygon.Count >= 3 && Geometry2.PointInPolygon(p, Polygon)) return true;
            if (Polygon.Count >= 2 && Geometry2.DistanceToPolygonPerimeter(p, Polygon) <= perimeterTol) return true;
            return p.DistanceTo(Centroid) <= centroidTol;
        }
    }

    /// <summary>Groups surveyed corner points and closed footprint linework into one
    /// FootprintGroup per physical structure, for the corner-surveyed categories named in the
    /// profile (vaults, cabinets, rectangular catch basins, handholes...). A closed footprint
    /// polyline is used whenever present; otherwise the corner points' convex hull is the footprint
    /// (rotation-independent -- never an axis-aligned bounding box). Anything uncertain -- too few
    /// corners, collinear corners, or points that could belong to more than one nearby structure --
    /// is marked for review rather than grouped silently. This runs on the survey features only and
    /// draws nothing.</summary>
    public static class FootprintGrouping
    {
        public static List<FootprintGroup> Build(IEnumerable<CompareFeature> surveyFeatures, CompareProfile profile)
        {
            var groups = new List<FootprintGroup>();
            if (profile == null || profile.Footprint == null || surveyFeatures == null) return groups;
            var rules = profile.Footprint;
            var cats = new HashSet<string>(rules.Categories ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            if (cats.Count == 0) return groups;

            var feats = surveyFeatures
                .Where(f => f != null && f.Class != null && !string.IsNullOrEmpty(f.Class.Category) && cats.Contains(f.Class.Category))
                .ToList();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Per category, so a vault corner is never grouped with a handhole corner.
            foreach (var cat in cats)
            {
                var inCat = feats.Where(f => string.Equals(f.Class.Category, cat, StringComparison.OrdinalIgnoreCase)).ToList();
                var lines = inCat.Where(f => f.Kind == FeatureKind.Line && f.Closed && f.Vertices != null && Ring(f.Vertices).Count >= 3).ToList();
                var points = inCat.Where(f => f.Kind == FeatureKind.Point && f.Handle != null).ToList();

                // 1) Closed footprint linework -> one reliable group each.
                foreach (var ln in lines)
                {
                    if (ln.Handle == null || used.Contains(ln.Handle)) continue;
                    var ring = Ring(ln.Vertices);
                    var g = new FootprintGroup
                    {
                        Category = cat,
                        Source = FootprintSource.Linework,
                        Quality = FootprintQuality.Clean,
                        PrimaryHandle = ln.Handle,
                        Polygon = ring,
                        Centroid = Geometry2.PolygonCentroid(ring)
                    };
                    g.MemberHandles.Add(ln.Handle);
                    used.Add(ln.Handle);
                    foreach (var pt in points)
                    {
                        if (used.Contains(pt.Handle)) continue;
                        foreach (var v in ring)
                            if (pt.Position.DistanceTo(v) <= rules.CornerSnapFeet) { g.MemberHandles.Add(pt.Handle); used.Add(pt.Handle); break; }
                    }
                    groups.Add(g);
                }

                // 2) Remaining corner points -> cluster within one footprint's size.
                var loose = points.Where(p => !used.Contains(p.Handle)).ToList();
                foreach (var cluster in Cluster(loose, rules.MaxSizeFeet))
                {
                    var g = new FootprintGroup { Category = cat, Source = FootprintSource.Corners, PrimaryHandle = cluster[0].Handle };
                    foreach (var p in cluster) { g.MemberHandles.Add(p.Handle); used.Add(p.Handle); }

                    var hull = Geometry2.ConvexHull(cluster.Select(p => p.Position).ToList());
                    g.Polygon = hull.Count >= 3 ? hull : new List<CPoint>();
                    g.Centroid = hull.Count >= 3 ? Geometry2.PolygonCentroid(hull) : Average(cluster.Select(p => p.Position));

                    var minCorners = Math.Max(3, rules.MinCorners);
                    if (cluster.Count < minCorners)
                    {
                        g.Quality = FootprintQuality.Incomplete;
                        g.Note = cluster.Count + " corner(s) surveyed; " + minCorners + " needed for a footprint.";
                    }
                    else if (hull.Count < 3)
                    {
                        g.Quality = FootprintQuality.Incomplete;
                        g.Note = "surveyed corners are collinear; no footprint area.";
                    }
                    else if (Span(hull) > rules.MaxSizeFeet || cluster.Count > rules.MaxCorners)
                    {
                        g.Quality = FootprintQuality.Ambiguous;
                        g.Note = "corners span more than one structure (" + Span(hull).ToString("0.0") + " ft) or there are too many; grouping needs review.";
                    }
                    else
                    {
                        g.Quality = FootprintQuality.Clean;
                    }
                    groups.Add(g);
                }
            }
            return groups;
        }

        /// <summary>Strip a repeated closing vertex so the ring is a simple vertex list.</summary>
        private static List<CPoint> Ring(IList<CPoint> v)
        {
            var r = new List<CPoint>(v);
            while (r.Count >= 2 && r[0].DistanceTo(r[r.Count - 1]) < 1e-7) r.RemoveAt(r.Count - 1);
            return r;
        }

        /// <summary>Single-link clustering: corner points within maxSize of an existing member join
        /// the cluster. Two structures farther apart than maxSize stay separate; two that are closer
        /// merge into one oversized cluster, which Build flags as Ambiguous rather than suppressing.</summary>
        private static List<List<CompareFeature>> Cluster(List<CompareFeature> points, double maxSize)
        {
            var clusters = new List<List<CompareFeature>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in points)
            {
                if (seen.Contains(p.Handle)) continue;
                var cluster = new List<CompareFeature> { p };
                seen.Add(p.Handle);
                var changed = true;
                while (changed)
                {
                    changed = false;
                    foreach (var q in points)
                    {
                        if (seen.Contains(q.Handle)) continue;
                        if (cluster.Any(c => c.Position.DistanceTo(q.Position) <= maxSize))
                        {
                            cluster.Add(q);
                            seen.Add(q.Handle);
                            changed = true;
                        }
                    }
                }
                clusters.Add(cluster);
            }
            return clusters;
        }

        /// <summary>The larger of a ring's width and height -- used to tell one structure from an
        /// over-merged pair, independent of orientation (it is the bbox of the hull, only for the
        /// size test, never as the footprint itself).</summary>
        private static double Span(IList<CPoint> ring)
        {
            if (ring == null || ring.Count == 0) return 0.0;
            double minX = ring[0].X, maxX = ring[0].X, minY = ring[0].Y, maxY = ring[0].Y;
            foreach (var p in ring)
            {
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
            }
            return Math.Max(maxX - minX, maxY - minY);
        }

        private static CPoint Average(IEnumerable<CPoint> pts)
        {
            double sx = 0, sy = 0; var n = 0;
            foreach (var p in pts) { sx += p.X; sy += p.Y; n++; }
            return n == 0 ? new CPoint(0, 0) : new CPoint(sx / n, sy / n);
        }
    }
}
