using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FieldCodes.Compare;

namespace FieldCodes.Integrate
{
    /// <summary>
    /// Consolidates many survey sources into one authoritative dataset, headless (no CAD). It reuses
    /// the existing classification, geometry and tolerance machinery; the integration-specific rules
    /// are the critical ones:
    ///  - A feature is suppressed ONLY with direct evidence that it duplicates a RETAINED feature.
    ///    Duplicate clusters are NOT unrestricted connected components (A~B and B~C never imply A~C).
    ///  - Linework is deduplicated by actual COVERAGE: only the duplicated stations are suppressed and
    ///    every unique extension is preserved; whole overlapping entities are never dropped.
    ///  - Representatives are chosen by merit (completeness, then a stable identity key), so the result
    ///    is independent of the order sources are processed.
    ///  - Measured values are never averaged, relocated or adjusted; conflicts are flagged, not fixed.
    ///  - Surface eligibility is recorded separately from plot/nonplot.
    /// </summary>
    public sealed class IntegrationEngine
    {
        private readonly CompareProfile _profile;
        private readonly FeatureClassifier _classifier;
        private readonly double _cell;
        private readonly bool _withinSource;

        /// <param name="profile">Tolerances and classification rules; the built-in default if null.</param>
        /// <param name="cellSize">Spatial-index cell size in drawing units.</param>
        /// <param name="compareWithinSource">OFF by default: integration reconciles features ACROSS
        /// source drawings, never a drawing against itself -- two distinct, nearby features in one
        /// survey are legitimate and must never match, suppress or flag each other. Turn it on only for
        /// an explicit internal-QC pass of a single drawing.</param>
        public IntegrationEngine(CompareProfile profile, double cellSize = 50.0, bool compareWithinSource = false)
        {
            _profile = profile ?? CompareProfile.CreateDefault();
            _classifier = new FeatureClassifier(_profile);
            _cell = cellSize;
            _withinSource = compareWithinSource;
        }

        public IntegrationResult Run(IList<IntegrationSource> sources)
        {
            var result = new IntegrationResult();
            if (sources == null || sources.Count == 0) return result;

            // Sources in a stable order (by id), so nothing downstream depends on call order.
            var ordered = sources.Where(s => s != null && s.Dataset != null)
                                  .OrderBy(s => s.SourceId, StringComparer.Ordinal).ToList();

            var upf = CheckCoordinates(ordered, result);

            // Tag every feature with its source and make sure it is classified.
            var owner = new Dictionary<CompareFeature, string>();
            var points = new List<CompareFeature>();
            var lines = new List<CompareFeature>();
            foreach (var src in ordered)
            {
                foreach (var f in src.Dataset.Features)
                {
                    if (f == null || !string.IsNullOrEmpty(f.ReadProblem)) { if (f != null) Emit(result, src.SourceId, f, IntegrationDisposition.Review, "could not be read: " + f.ReadProblem); continue; }
                    if (f.Class == null) f.Class = _classifier.Classify(f);
                    owner[f] = src.SourceId;
                    if (f.Kind == FeatureKind.Point) points.Add(f);
                    else if (f.Kind == FeatureKind.Line) lines.Add(f);
                    else Emit(result, src.SourceId, f, IntegrationDisposition.Retained, "annotation / other, retained with its feature");
                }
            }

            IntegratePoints(points, owner, upf, result);
            IntegrateLines(lines, owner, upf, result);
            ReconcilePointNumbers(points, owner, upf, result);
            return result;
        }

        // ------------------------------------------------------------------ coordinates

        private double CheckCoordinates(IList<IntegrationSource> sources, IntegrationResult result)
        {
            double upf = 0;
            string cs = null, hu = null, vu = null, vd = null; string first = null;
            foreach (var s in sources)
            {
                if (s.UnitsPerFoot > 0 && upf == 0) upf = s.UnitsPerFoot;
                if (first == null) { first = s.SourceId; cs = s.CoordinateSystem; hu = s.HorizontalUnit; vu = s.VerticalUnit; vd = s.VerticalDatum; continue; }
                if (!SameMeta(cs, s.CoordinateSystem)) result.CoordinateIssues.Add(string.Format("Coordinate system differs: {0} has '{1}', {2} has '{3}'", first, cs ?? "(unset)", s.SourceId, s.CoordinateSystem ?? "(unset)"));
                if (!SameMeta(hu, s.HorizontalUnit)) result.CoordinateIssues.Add(string.Format("Horizontal unit differs: {0}='{1}', {2}='{3}'", first, hu ?? "(unset)", s.SourceId, s.HorizontalUnit ?? "(unset)"));
                if (!SameMeta(vu, s.VerticalUnit)) result.CoordinateIssues.Add(string.Format("Vertical unit differs: {0}='{1}', {2}='{3}'", first, vu ?? "(unset)", s.SourceId, s.VerticalUnit ?? "(unset)"));
                if (!SameMeta(vd, s.VerticalDatum)) result.CoordinateIssues.Add(string.Format("Vertical datum differs: {0}='{1}', {2}='{3}'", first, vd ?? "(unset)", s.SourceId, s.VerticalDatum ?? "(unset)"));
                if (s.UnitsPerFoot > 0 && Math.Abs(s.UnitsPerFoot - upf) > 1e-9) result.CoordinateIssues.Add(string.Format("Units-per-foot differs: {0}={1}, {2}={3} -- coordinates are not directly comparable", first, upf, s.SourceId, s.UnitsPerFoot));
            }
            return upf > 0 ? upf : 1.0;
        }

        private static bool SameMeta(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b)) return true;
            return string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------ points

        private void IntegratePoints(List<CompareFeature> points, Dictionary<CompareFeature, string> owner, double upf, IntegrationResult result)
        {
            if (points.Count == 0) return;
            var grid = new SpatialGrid(points, _cell);
            var order = points.OrderByDescending(Merit).ThenBy(f => Key(owner, f), StringComparer.Ordinal).ToList();
            var assigned = new Dictionary<CompareFeature, FeatureVerdict>();
            var recordByRep = new Dictionary<string, PointNumberRecord>();
            var conflicted = new HashSet<CompareFeature>();

            foreach (var f in order)
            {
                if (assigned.ContainsKey(f)) continue;
                var rep = Emit(result, owner[f], f, IntegrationDisposition.Retained, "authoritative (highest-merit at this location)");
                assigned[f] = rep;
                // If an earlier pass flagged this feature as conflicting with another, it is retained
                // but marked for review and kept out of the surface (never silently in production mapping).
                if (conflicted.Contains(f)) { rep.Conflicted = true; rep.SurfaceEligible = false; }

                var searchTol = Feet(_profile.PointTolerance(_profile.Category(f.Class.Category)), upf);
                foreach (var n in grid.QueryFeatures(Box2.Of(f.Position).Expand(searchTol)))
                {
                    if (ReferenceEquals(n, f) || assigned.ContainsKey(n)) continue;
                    if (!_withinSource && owner[n] == owner[f]) continue;   // reconcile ACROSS sources only; a drawing is never compared to itself
                    string kind; double ev;
                    var rel = Relate(f, n, upf, out ev, out kind);
                    if (rel == Rel.Duplicate)
                    {
                        var v = Emit(result, owner[n], n, IntegrationDisposition.Suppressed, "duplicate of " + rep.Key + " (" + kind + ")");
                        v.RepresentativeKey = rep.Key; v.Evidence = ev; v.SurfaceEligible = false;
                        assigned[n] = v;
                        var pnr = PnrFor(recordByRep, result, rep, f);   // created lazily, only when a duplicate is folded in
                        AddMember(pnr, owner[n], n);                     // keep the suppressed point's number under the retained point
                    }
                    else if (rel == Rel.Conflict)
                    {
                        // Coincident but NOT a confident duplicate: flag it, leave n to be retained on
                        // its own merits (never silently suppressed or dropped). Both the representative
                        // and the conflicting point are marked for review and kept out of the surface, so
                        // an unresolved conflict is visible and can never silently feed surface generation.
                        result.Review.Add(new IntegrationReviewItem { Kind = kind, SourceId = owner[f], Handle = f.Handle, OtherSourceId = owner[n], OtherHandle = n.Handle, Detail = kind + " at " + rep.Key });
                        conflicted.Add(f); conflicted.Add(n);
                        rep.Conflicted = true; rep.SurfaceEligible = false;
                    }
                }
            }
        }

        private enum Rel { None, Duplicate, Conflict }

        /// <summary>Direct, pairwise relationship between two coincident points. Duplicate requires
        /// agreement of identity (same category, or same inferred system / shared code) AND tight
        /// coincidence; anything coincident-but-uncertain, cross-type, cross-system, or with a real
        /// vertical/location difference is a Conflict (flagged), never a silent duplicate.</summary>
        private Rel Relate(CompareFeature a, CompareFeature b, double upf, out double evidence, out string kind)
        {
            evidence = 0; kind = null;
            var h = Horizontal(a.Position, b.Position);
            var searchTol = Feet(_profile.PointTolerance(_profile.Category(a.Class.Category)), upf);
            if (h > searchTol) return Rel.None;
            var tight = Feet(_profile.PointDiscrepancyTolerance(_profile.Category(a.Class.Category)), upf);

            var ca = a.Class; var cb = b.Class;
            bool sameCat = !ca.IsUnknown && !cb.IsUnknown && string.Equals(ca.Category, cb.Category, StringComparison.OrdinalIgnoreCase);
            bool bothKnownDiff = !ca.IsUnknown && !cb.IsUnknown && !sameCat;

            // Identity agreement
            bool agree = sameCat;
            if (!agree && (ca.IsUnknown || cb.IsUnknown))
            {
                var sa = FeatureClassifier.SystemHint(a); var sb = FeatureClassifier.SystemHint(b);
                if (!string.IsNullOrEmpty(sa) && !string.IsNullOrEmpty(sb))
                {
                    if (string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase)) agree = true;
                    else { kind = "classification-conflict"; return Rel.Conflict; }  // different inferred systems
                }
                else if (FeatureClassifier.ShareIdentity(a, b)) agree = true;
                else { kind = "ambiguous-coincident"; return Rel.Conflict; }           // coincident, no identity evidence
            }
            if (bothKnownDiff)
            {
                // Two different classifications at effectively the same point is questionable (a
                // likely mis-code or a real conflict) -> flag it. Mere proximity (beyond the
                // same-monument tolerance) is just neighbouring features -> leave alone.
                if (h <= tight) { kind = "classification-conflict"; return Rel.Conflict; }
                return Rel.None;
            }
            if (!agree) { kind = "ambiguous-coincident"; return Rel.Conflict; }

            // Vertical: real elevation difference beyond tolerance -> same place, different measured Z -> review.
            if (a.Elevation.HasValue && b.Elevation.HasValue)
            {
                var elevTol = Feet(_profile.ElevationTolerance(_profile.Category(a.Class.Category)), upf);
                if (Math.Abs(a.Elevation.Value - b.Elevation.Value) > elevTol) { kind = "elevation-discrepancy"; return Rel.Conflict; }
            }

            if (h <= tight) { evidence = sameCat ? 0.9 : 0.7; kind = sameCat ? "same category, coincident" : "same system/identity, coincident"; return Rel.Duplicate; }
            kind = "location-discrepancy"; return Rel.Conflict;   // same feature, measured apart -> flag, do not suppress
        }

        // ------------------------------------------------------------------ point numbers

        private void ReconcilePointNumbers(List<CompareFeature> points, Dictionary<CompareFeature, string> owner, double upf, IntegrationResult result)
        {
            var byNumber = new Dictionary<long, List<CompareFeature>>();
            foreach (var f in points)
            {
                var n = NumberOf(f);
                if (!n.HasValue) continue;
                List<CompareFeature> list;
                if (!byNumber.TryGetValue(n.Value, out list)) { list = new List<CompareFeature>(); byNumber[n.Value] = list; }
                list.Add(f);
            }
            foreach (var kv in byNumber)
            {
                var fs = kv.Value;
                if (fs.Count < 2) continue;
                // Same number across sources with coordinates that are NOT coincident -> a genuine
                // collision that must be resolved by a person (never auto-renumbered or moved).
                for (var i = 0; i < fs.Count; i++)
                    for (var j = i + 1; j < fs.Count; j++)
                    {
                        if (owner[fs[i]] == owner[fs[j]]) continue;   // within one drawing numbers are unique already
                        var h = Horizontal(fs[i].Position, fs[j].Position);
                        var tol = Feet(_profile.PointDiscrepancyTolerance(_profile.Category(fs[i].Class.Category)), upf);
                        if (h > tol)
                            result.Review.Add(new IntegrationReviewItem
                            {
                                Kind = "point-number-collision",
                                SourceId = owner[fs[i]], Handle = fs[i].Handle,
                                OtherSourceId = owner[fs[j]], OtherHandle = fs[j].Handle,
                                Detail = string.Format(CultureInfo.InvariantCulture, "point number {0} used for two different locations ({1:0.00} ft apart)", kv.Key, h / upf)
                            });
                    }
            }
        }

        // ------------------------------------------------------------------ lines (coverage)

        private void IntegrateLines(List<CompareFeature> lines, Dictionary<CompareFeature, string> owner, double upf, IntegrationResult result)
        {
            if (lines.Count == 0) return;
            var usable = lines.Where(l => l.Vertices != null && l.Vertices.Count >= 2).ToList();
            foreach (var l in lines.Where(l => l.Vertices == null || l.Vertices.Count < 2))
                Emit(result, owner[l], l, IntegrationDisposition.Retained, "degenerate linework retained unchanged");
            var grid = new SpatialGrid(usable, _cell);
            var order = usable.OrderByDescending(Merit).ThenBy(f => Key(owner, f), StringComparer.Ordinal).ToList();
            var retained = new List<CompareFeature>();

            foreach (var l in order)
            {
                var offTol = Feet(_profile.LineOffsetTolerance(_profile.Category(l.Class.Category)), upf);
                var angTol = _profile.AngleTolerance(_profile.Category(l.Class.Category));
                var candidates = grid.QueryFeatures(l.Bounds.Expand(offTol * 4))
                    .Where(c => !ReferenceEquals(c, l) && retained.Contains(c)
                                && (_withinSource || owner[c] != owner[l])   // coverage only from OTHER sources
                                && Equivalent(l, c))
                    .ToList();

                double total;
                var covered = CoveredIntervals(l, candidates, offTol, angTol, out total);
                var coveredLen = covered.Sum(iv => iv.End - iv.Start);
                if (candidates.Count == 0 || coveredLen <= offTol)
                {
                    Emit(result, owner[l], l, IntegrationDisposition.Retained, "unique linework (no retained coverage)");
                    retained.Add(l);
                    continue;
                }
                var uncovered = Complement(covered, total);
                var uncoveredLen = uncovered.Sum(iv => iv.End - iv.Start);
                if (uncoveredLen <= offTol)
                {
                    var v = Emit(result, owner[l], l, IntegrationDisposition.Suppressed, "fully duplicated by retained linework");
                    v.SuppressedIntervals = covered; v.SurfaceEligible = false;
                }
                else
                {
                    var v = Emit(result, owner[l], l, IntegrationDisposition.Suppressed, "partially duplicated; unique extensions preserved");
                    v.SuppressedIntervals = covered; v.RetainedIntervals = uncovered; v.SurfaceEligible = true;
                    // The unique remainder stays available to cover later, lower-merit lines.
                    retained.Add(l);
                }
            }
        }

        private List<CoverageInterval> CoveredIntervals(CompareFeature line, List<CompareFeature> candidates, double offTol, double angTol, out double total)
        {
            var v = line.Vertices;
            var stations = Stations(v);
            total = stations[stations.Length - 1];
            var step = Math.Max(total / 200.0, Math.Min(offTol, total / 4.0));
            if (step <= 0) step = total;
            var samples = Geometry2.SampleStations(stations, step);
            var flags = new bool[samples.Count];
            for (var i = 0; i < samples.Count; i++)
            {
                var p = Geometry2.PointAtStation(v, stations, samples[i]);
                var dir = DirectionAt(v, stations, samples[i]);
                foreach (var c in candidates)
                {
                    var cs = Stations(c.Vertices);
                    double cstation; int seg;
                    var d = Geometry2.ClosestOnPolyline(p, c.Vertices, cs, out cstation, out seg);
                    if (d > offTol) continue;
                    var cdir = DirectionAt(c.Vertices, cs, cstation);
                    var ang = Geometry2.AngleBetweenUndirected(dir[0], dir[1], cdir[0], cdir[1]);
                    if (ang <= angTol) { flags[i] = true; break; }
                }
            }
            // runs of covered samples -> intervals (stations in drawing units)
            var intervals = new List<CoverageInterval>();
            int start = -1;
            for (var i = 0; i < flags.Length; i++)
            {
                if (flags[i] && start < 0) start = i;
                if ((!flags[i] || i == flags.Length - 1) && start >= 0)
                {
                    var endIdx = flags[i] ? i : i - 1;
                    intervals.Add(new CoverageInterval { Start = samples[start], End = samples[endIdx] });
                    start = -1;
                }
            }
            return intervals;
        }

        private static List<CoverageInterval> Complement(List<CoverageInterval> covered, double total)
        {
            var gaps = new List<CoverageInterval>();
            double at = 0;
            foreach (var iv in covered.OrderBy(x => x.Start))
            {
                if (iv.Start - at > 1e-6) gaps.Add(new CoverageInterval { Start = at, End = iv.Start });
                at = Math.Max(at, iv.End);
            }
            if (total - at > 1e-6) gaps.Add(new CoverageInterval { Start = at, End = total });
            return gaps;
        }

        private bool Equivalent(CompareFeature a, CompareFeature b)
        {
            var ca = a.Class; var cb = b.Class;
            if (!ca.IsUnknown && !cb.IsUnknown) return string.Equals(ca.Category, cb.Category, StringComparison.OrdinalIgnoreCase);
            var sa = FeatureClassifier.SystemHint(a); var sb = FeatureClassifier.SystemHint(b);
            if (!string.IsNullOrEmpty(sa) && !string.IsNullOrEmpty(sb)) return string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase);
            return FeatureClassifier.ShareIdentity(a, b) || ca.IsUnknown && cb.IsUnknown; // two unmapped coincident strings compare by geometry
        }

        // ------------------------------------------------------------------ helpers

        private double Merit(CompareFeature f)
        {
            double m = 0;
            if (f.Class != null && !f.Class.IsUnknown) m += 1000;
            if (f.Elevation.HasValue) m += 100;
            if (!string.IsNullOrEmpty(f.Description)) m += 10;
            if (f.Attributes != null) m += f.Attributes.Count;
            if (f.Kind == FeatureKind.Line && f.Vertices != null) m += Math.Min(Geometry2.Length(f.Vertices), 100000) * 0.001;
            if (f.Class != null) m += f.Class.Confidence;
            return m;
        }

        private static string Key(Dictionary<CompareFeature, string> owner, CompareFeature f)
        {
            string s; owner.TryGetValue(f, out s);
            return (s ?? string.Empty) + "|" + (f.Handle ?? string.Empty);
        }

        private static double Feet(double feet, double upf) { return feet * upf; }

        private static double Horizontal(CPoint a, CPoint b)
        {
            var dx = a.X - b.X; var dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static long? NumberOf(CompareFeature f)
        {
            var s = f.Attribute("PointNumber");
            long n;
            if (!string.IsNullOrEmpty(s) && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n;
            return null;
        }

        private static double[] Stations(IList<CPoint> v)
        {
            var s = new double[v.Count];
            for (var i = 1; i < v.Count; i++) s[i] = s[i - 1] + Horizontal(v[i - 1], v[i]);
            return s;
        }

        private static double[] DirectionAt(IList<CPoint> v, double[] stations, double station)
        {
            int seg = 0;
            for (var i = 1; i < stations.Length; i++) { if (station <= stations[i]) { seg = i - 1; break; } seg = i - 1; }
            var a = v[seg]; var b = v[Math.Min(seg + 1, v.Count - 1)];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var len = Math.Sqrt(dx * dx + dy * dy);
            return len < 1e-9 ? new[] { 1.0, 0.0 } : new[] { dx / len, dy / len };
        }

        private FeatureVerdict Emit(IntegrationResult result, string sourceId, CompareFeature f, IntegrationDisposition d, string reason)
        {
            var v = new FeatureVerdict { SourceId = sourceId, Feature = f, Disposition = d, Reason = reason };
            if (d == IntegrationDisposition.Suppressed) v.SurfaceEligible = false;
            result.Verdicts.Add(v);
            return v;
        }

        private PointNumberRecord PnrFor(Dictionary<string, PointNumberRecord> map, IntegrationResult result, FeatureVerdict rep, CompareFeature f)
        {
            PointNumberRecord r;
            if (!map.TryGetValue(rep.Key, out r))
            {
                r = new PointNumberRecord { RetainedKey = rep.Key, RetainedNumber = NumberOf(f) };
                AddMember(r, rep.SourceId, f);
                map[rep.Key] = r;
                result.PointNumbers.Add(r);
            }
            return r;
        }

        private static void AddMember(PointNumberRecord r, string sourceId, CompareFeature f)
        {
            if (r == null) return;
            var n = NumberOf(f);
            r.Members.Add(string.Format(CultureInfo.InvariantCulture, "{0}:{1}@{2}", sourceId, n.HasValue ? n.Value.ToString(CultureInfo.InvariantCulture) : "(none)", f.Handle ?? ""));
        }
    }
}
