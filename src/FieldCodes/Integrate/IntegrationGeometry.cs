using System;
using System.Collections.Generic;
using FieldCodes.Compare;

namespace FieldCodes.Integrate
{
    /// <summary>Geometry for rebuilding retained linework in the consolidated drawing. CAD-free so
    /// the station-to-geometry reconstruction a partial-line extension depends on is unit-tested.</summary>
    public static class IntegrationGeometry
    {
        /// <summary>The vertices of a line restricted to one station interval: the interpolated
        /// point at <paramref name="start"/>, every original vertex strictly inside, then the
        /// interpolated point at <paramref name="end"/>. Elevations are carried by interpolation, so
        /// a partially-suppressed line's unique extension rebuilds as the real polyline (with its Z),
        /// not a straight chord. Consecutive coincident points are collapsed.</summary>
        public static List<CPoint> IntervalPolyline(IList<CPoint> vertices, double[] stations, double start, double end)
        {
            var pts = new List<CPoint>();
            if (vertices == null || vertices.Count == 0) return pts;
            if (vertices.Count == 1) { pts.Add(vertices[0]); return pts; }
            if (end < start) { var t = start; start = end; end = t; }
            const double eps = 1e-6;

            pts.Add(Geometry2.PointAtStation(vertices, stations, start));
            for (var i = 0; i < vertices.Count && i < stations.Length; i++)
                if (stations[i] > start + eps && stations[i] < end - eps) pts.Add(vertices[i]);
            pts.Add(Geometry2.PointAtStation(vertices, stations, end));
            return Dedupe(pts);
        }

        /// <summary>Full vertices when fully retained, otherwise one polyline per retained interval.
        /// Never returns a single representative for overlapping linework: each unique extension is
        /// its own polyline, so nothing unique is dropped.</summary>
        public static List<List<CPoint>> RetainedPolylines(CompareFeature line, IList<CoverageInterval> retainedIntervals)
        {
            var result = new List<List<CPoint>>();
            if (line == null || line.Vertices == null || line.Vertices.Count == 0) return result;
            if (retainedIntervals == null || retainedIntervals.Count == 0)
            {
                result.Add(new List<CPoint>(line.Vertices));
                return result;
            }
            var stations = line.Stations;
            foreach (var iv in retainedIntervals)
            {
                var span = IntervalPolyline(line.Vertices, stations, iv.Start, iv.End);
                if (span.Count >= 2) result.Add(span);
            }
            return result;
        }

        private static List<CPoint> Dedupe(List<CPoint> pts)
        {
            var outp = new List<CPoint>(pts.Count);
            foreach (var p in pts)
            {
                if (outp.Count > 0)
                {
                    var q = outp[outp.Count - 1];
                    var dz = (p.HasZ && q.HasZ) ? p.Z - q.Z : 0.0;
                    if (Math.Abs(p.X - q.X) < 1e-9 && Math.Abs(p.Y - q.Y) < 1e-9 && Math.Abs(dz) < 1e-9) continue;
                }
                outp.Add(p);
            }
            return outp;
        }
    }
}
