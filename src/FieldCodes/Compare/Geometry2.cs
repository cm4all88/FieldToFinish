using System;
using System.Collections.Generic;

namespace FieldCodes.Compare
{
    /// <summary>Plain 2D geometry over chorded polylines. Pure functions, unit tested.</summary>
    public static class Geometry2
    {
        /// <summary>Distance from p to segment ab; t is the parameter of the closest point (0..1).</summary>
        public static double DistanceToSegment(CPoint p, CPoint a, CPoint b, out double t)
        {
            var dx = b.X - a.X;
            var dy = b.Y - a.Y;
            var len2 = dx * dx + dy * dy;
            if (len2 <= 1e-18)
            {
                t = 0;
                return p.DistanceTo(a);
            }
            t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
            if (t < 0) t = 0; else if (t > 1) t = 1;
            var cx = a.X + t * dx;
            var cy = a.Y + t * dy;
            var ex = p.X - cx;
            var ey = p.Y - cy;
            return Math.Sqrt(ex * ex + ey * ey);
        }

        /// <summary>Closest point on a chorded polyline. Returns the distance; outputs the
        /// station along the polyline and the index of the segment hit.</summary>
        public static double ClosestOnPolyline(CPoint p, IList<CPoint> v, double[] stations, out double station, out int segment)
        {
            station = 0;
            segment = -1;
            if (v == null || v.Count == 0) return double.MaxValue;
            if (v.Count == 1) { segment = 0; return p.DistanceTo(v[0]); }

            var best = double.MaxValue;
            for (var i = 0; i < v.Count - 1; i++)
            {
                double t;
                var d = DistanceToSegment(p, v[i], v[i + 1], out t);
                if (d < best)
                {
                    best = d;
                    segment = i;
                    station = stations[i] + t * (stations[i + 1] - stations[i]);
                }
            }
            return best;
        }

        /// <summary>Angle in degrees (0..90) between two directions ignoring sense, so a
        /// reversed line runs "the same way" as its original.</summary>
        public static double AngleBetweenUndirected(double ax, double ay, double bx, double by)
        {
            var la = Math.Sqrt(ax * ax + ay * ay);
            var lb = Math.Sqrt(bx * bx + by * by);
            if (la < 1e-12 || lb < 1e-12) return 0;
            var cos = Math.Abs((ax * bx + ay * by) / (la * lb));
            if (cos > 1) cos = 1;
            return Math.Acos(cos) * 180.0 / Math.PI;
        }

        /// <summary>Point at a station along the polyline (clamped to its ends).</summary>
        public static CPoint PointAtStation(IList<CPoint> v, double[] stations, double s)
        {
            if (v.Count == 1) return v[0];
            if (s <= 0) return v[0];
            var last = stations[stations.Length - 1];
            if (s >= last) return v[v.Count - 1];
            var i = SegmentAt(stations, s);
            var segLen = stations[i + 1] - stations[i];
            var t = segLen <= 1e-12 ? 0 : (s - stations[i]) / segLen;
            var a = v[i];
            var b = v[i + 1];
            var z = a.HasZ && b.HasZ ? a.Z + t * (b.Z - a.Z) : double.NaN;
            return new CPoint(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y), z);
        }

        /// <summary>Unit direction of the segment containing the station.</summary>
        public static void DirectionAtStation(IList<CPoint> v, double[] stations, double s, out double dx, out double dy)
        {
            dx = 1; dy = 0;
            if (v.Count < 2) return;
            var i = SegmentAt(stations, Math.Max(0, Math.Min(s, stations[stations.Length - 1])));
            // A zero-length segment borrows the next real one.
            while (i < v.Count - 2 && stations[i + 1] - stations[i] <= 1e-12) i++;
            var a = v[i];
            var b = v[i + 1];
            dx = b.X - a.X;
            dy = b.Y - a.Y;
            var l = Math.Sqrt(dx * dx + dy * dy);
            if (l > 1e-12) { dx /= l; dy /= l; }
        }

        /// <summary>Index i with stations[i] &lt;= s &lt; stations[i+1] (binary search).</summary>
        public static int SegmentAt(double[] stations, double s)
        {
            var lo = 0;
            var hi = stations.Length - 2;
            if (hi < 0) return 0;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (stations[mid] <= s) lo = mid; else hi = mid - 1;
            }
            return lo;
        }

        /// <summary>Stations to sample: every vertex plus a regular step, sorted and deduped.</summary>
        public static List<double> SampleStations(double[] stations, double step)
        {
            var result = new List<double>();
            if (stations.Length == 0) return result;
            var length = stations[stations.Length - 1];
            if (step <= 0) step = 1.0;
            foreach (var s in stations) result.Add(s);
            for (var s = step; s < length; s += step) result.Add(s);
            result.Sort();
            var deduped = new List<double>(result.Count);
            foreach (var s in result)
                if (deduped.Count == 0 || s - deduped[deduped.Count - 1] > 1e-9) deduped.Add(s);
            return deduped;
        }

        /// <summary>Ray-casting point-in-polygon. Points on the edge count as inside.</summary>
        public static bool PointInPolygon(CPoint p, IList<CPoint> polygon)
        {
            if (polygon == null || polygon.Count < 3) return false;
            var inside = false;
            var n = polygon.Count;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                var a = polygon[i];
                var b = polygon[j];
                double t;
                if (DistanceToSegment(p, a, b, out t) < 1e-9) return true;
                if ((a.Y > p.Y) != (b.Y > p.Y))
                {
                    var x = (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X;
                    if (p.X < x) inside = !inside;
                }
            }
            return inside;
        }

        /// <summary>Length of a chorded polyline.</summary>
        public static double Length(IList<CPoint> v)
        {
            double l = 0;
            for (var i = 1; i < v.Count; i++) l += v[i - 1].DistanceTo(v[i]);
            return l;
        }

        /// <summary>Area-weighted centroid of a closed ring, independent of its rotation (it uses
        /// the real coordinates, never an axis-aligned box). Falls back to the vertex average for a
        /// degenerate (zero-area) ring. The ring may omit or repeat the closing vertex.</summary>
        public static CPoint PolygonCentroid(IList<CPoint> poly)
        {
            if (poly == null || poly.Count == 0) return new CPoint(0, 0);
            if (poly.Count < 3) return VertexAverage(poly);
            var n = poly.Count;
            double cx = 0, cy = 0, twiceArea = 0;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                var cross = poly[j].X * poly[i].Y - poly[i].X * poly[j].Y;
                twiceArea += cross;
                cx += (poly[j].X + poly[i].X) * cross;
                cy += (poly[j].Y + poly[i].Y) * cross;
            }
            if (Math.Abs(twiceArea) < 1e-9) return VertexAverage(poly);
            var f = 1.0 / (3.0 * twiceArea);
            return new CPoint(cx * f, cy * f);
        }

        private static CPoint VertexAverage(IList<CPoint> pts)
        {
            double sx = 0, sy = 0;
            foreach (var p in pts) { sx += p.X; sy += p.Y; }
            return new CPoint(sx / pts.Count, sy / pts.Count);
        }

        /// <summary>Shortest distance from a point to a closed ring's perimeter (the closing edge
        /// included). Zero when the point lies on an edge.</summary>
        public static double DistanceToPolygonPerimeter(CPoint p, IList<CPoint> poly)
        {
            if (poly == null || poly.Count == 0) return double.PositiveInfinity;
            if (poly.Count == 1) return p.DistanceTo(poly[0]);
            var n = poly.Count;
            var best = double.PositiveInfinity;
            double t;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                var d = DistanceToSegment(p, poly[j], poly[i], out t);
                if (d < best) best = d;
            }
            return best;
        }

        /// <summary>Convex hull (counter-clockwise), by Andrew's monotone chain. Rotation-
        /// independent: it gives the true footprint ring of a set of surveyed corners, never an
        /// axis-aligned bounding box. Returns the distinct input points when there are fewer than
        /// three of them.</summary>
        public static List<CPoint> ConvexHull(IList<CPoint> pts)
        {
            var p = new List<CPoint>();
            if (pts != null)
                foreach (var q in pts)
                {
                    var dup = false;
                    foreach (var e in p) if (Math.Abs(e.X - q.X) < 1e-7 && Math.Abs(e.Y - q.Y) < 1e-7) { dup = true; break; }
                    if (!dup) p.Add(q);
                }
            if (p.Count < 3) return p;
            p.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var hull = new List<CPoint>();
            foreach (var q in p)
            {
                while (hull.Count >= 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], q) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(q);
            }
            var lower = hull.Count + 1;
            for (var i = p.Count - 2; i >= 0; i--)
            {
                var q = p[i];
                while (hull.Count >= lower && Cross(hull[hull.Count - 2], hull[hull.Count - 1], q) <= 0) hull.RemoveAt(hull.Count - 1);
                hull.Add(q);
            }
            hull.RemoveAt(hull.Count - 1);
            return hull;
        }

        private static double Cross(CPoint o, CPoint a, CPoint b)
        {
            return (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        }

        /// <summary>Chords an arc defined by three points: start, a point on the arc, end.
        /// Used by tests and by readers that only know a bulge-free arc.</summary>
        public static List<CPoint> ChordArc(CPoint center, double radius, double startAngle, double endAngle, bool counterClockwise, double chordTolerance)
        {
            var points = new List<CPoint>();
            var sweep = counterClockwise ? endAngle - startAngle : startAngle - endAngle;
            while (sweep < 0) sweep += 2 * Math.PI;
            if (sweep <= 1e-12) sweep = 2 * Math.PI;
            // Segment count from the sagitta: tolerance = r(1 - cos(theta/2)); never more
            // than 10 degrees per chord, so tight returns chord finely enough that two
            // independent chordings of one arc stay within the direction tolerance.
            var maxTheta = chordTolerance > 0 && chordTolerance < radius ? 2 * Math.Acos(1 - chordTolerance / radius) : Math.PI / 18;
            if (maxTheta <= 0 || double.IsNaN(maxTheta)) maxTheta = Math.PI / 18;
            maxTheta = Math.Min(maxTheta, Math.PI / 18);
            var n = Math.Max(2, (int)Math.Ceiling(sweep / maxTheta));
            for (var i = 0; i <= n; i++)
            {
                var a = startAngle + (counterClockwise ? 1 : -1) * sweep * i / n;
                points.Add(new CPoint(center.X + radius * Math.Cos(a), center.Y + radius * Math.Sin(a)));
            }
            return points;
        }

        /// <summary>Where segments ab and cd cross, as parameters along each (0..1); false
        /// when parallel or not crossing within both.</summary>
        public static bool SegmentsIntersect(CPoint a, CPoint b, CPoint c, CPoint d, out double t, out double u)
        {
            t = u = 0;
            var r1x = b.X - a.X; var r1y = b.Y - a.Y;
            var r2x = d.X - c.X; var r2y = d.Y - c.Y;
            var denominator = r1x * r2y - r1y * r2x;
            if (Math.Abs(denominator) < 1e-12) return false;
            var qx = c.X - a.X; var qy = c.Y - a.Y;
            t = (qx * r2y - qy * r2x) / denominator;
            u = (qx * r1y - qy * r1x) / denominator;
            return t >= -1e-9 && t <= 1 + 1e-9 && u >= -1e-9 && u <= 1 + 1e-9;
        }

        /// <summary>
        /// The parts of a chorded polyline that lie inside a polygon (or outside, when
        /// inverted), as separate polylines. Each segment is cut at every polygon edge it
        /// crosses and each piece is kept by where its midpoint lies, so geometry that an
        /// xref clip hides never takes part in a comparison.
        /// </summary>
        public static List<List<CPoint>> ClipPolylineToPolygon(IList<CPoint> v, IList<CPoint> polygon, bool inverted)
        {
            var pieces = new List<List<CPoint>>();
            if (v == null || v.Count < 2 || polygon == null || polygon.Count < 3) return pieces;
            List<CPoint> current = null;
            for (var i = 0; i + 1 < v.Count; i++)
            {
                var a = v[i];
                var b = v[i + 1];
                var cuts = new List<double> { 0.0, 1.0 };
                for (int j = 0, k = polygon.Count - 1; j < polygon.Count; k = j++)
                {
                    double t, u;
                    if (SegmentsIntersect(a, b, polygon[j], polygon[k], out t, out u) && t > 1e-9 && t < 1 - 1e-9) cuts.Add(t);
                }
                cuts.Sort();
                for (var c = 0; c + 1 < cuts.Count; c++)
                {
                    var t0 = cuts[c];
                    var t1 = cuts[c + 1];
                    if (t1 - t0 < 1e-9) continue;
                    var p0 = Lerp(a, b, t0);
                    var p1 = Lerp(a, b, t1);
                    var mid = Lerp(a, b, (t0 + t1) / 2);
                    var inside = PointInPolygon(mid, polygon);
                    if (inside == inverted)
                    {
                        current = null;
                        continue;
                    }
                    if (current == null || current[current.Count - 1].DistanceTo(p0) > 1e-9)
                    {
                        current = new List<CPoint> { p0 };
                        pieces.Add(current);
                    }
                    current.Add(p1);
                }
            }
            pieces.RemoveAll(p => p.Count < 2 || Length(p) < 1e-9);
            return pieces;
        }

        private static CPoint Lerp(CPoint a, CPoint b, double t)
        {
            var z = a.HasZ && b.HasZ ? a.Z + t * (b.Z - a.Z) : double.NaN;
            return new CPoint(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y), z);
        }

        /// <summary>Chords a polyline segment with a bulge (AutoCAD convention: tan of a
        /// quarter of the included angle, positive counter-clockwise).</summary>
        public static List<CPoint> ChordBulge(CPoint a, CPoint b, double bulge, double chordTolerance)
        {
            var points = new List<CPoint>();
            if (Math.Abs(bulge) < 1e-12)
            {
                points.Add(a);
                points.Add(b);
                return points;
            }
            var chord = a.DistanceTo(b);
            if (chord < 1e-12) { points.Add(a); return points; }
            var theta = 4 * Math.Atan(Math.Abs(bulge));             // included angle
            var radius = chord / (2 * Math.Sin(theta / 2));
            var mx = (a.X + b.X) / 2;
            var my = (a.Y + b.Y) / 2;
            var d = Math.Sqrt(Math.Max(0, radius * radius - chord * chord / 4));
            // Perpendicular to the chord; the centre sits on the left for a positive bulge
            // when the arc is less than a half circle, on the right otherwise.
            var nx = -(b.Y - a.Y) / chord;
            var ny = (b.X - a.X) / chord;
            var side = (bulge > 0) == (Math.Abs(bulge) <= 1) ? 1 : -1;
            var cx = mx + side * d * nx;
            var cy = my + side * d * ny;
            var startAngle = Math.Atan2(a.Y - cy, a.X - cx);
            var endAngle = Math.Atan2(b.Y - cy, b.X - cx);
            var arc = ChordArc(new CPoint(cx, cy), radius, startAngle, endAngle, bulge > 0, chordTolerance);
            // Keep exact ends.
            arc[0] = new CPoint(a.X, a.Y, a.Z);
            arc[arc.Count - 1] = new CPoint(b.X, b.Y, b.Z);
            return arc;
        }
    }
}
