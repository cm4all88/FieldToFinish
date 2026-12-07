using System.Collections.Generic;
using FieldCodes.Compare;

namespace FieldCodes.Integrate
{
    /// <summary>What becomes of a source feature in the consolidated dataset.</summary>
    public enum IntegrationDisposition
    {
        /// <summary>Kept as authoritative in the consolidated drawing.</summary>
        Retained,
        /// <summary>A confirmed duplicate of a retained feature (direct evidence); its duplicated
        /// portion is not re-drawn. Lines may be partially suppressed (see SuppressedIntervals).</summary>
        Suppressed,
        /// <summary>Questionable: coincident but not confidently the same, a conflict, or a point-number
        /// collision. Never suppressed automatically -- a person decides.</summary>
        Review
    }

    /// <summary>One source drawing's extracted features plus its declared coordinate context.
    /// SourceId is a STABLE identity (e.g. file name), never the order the drawing was processed,
    /// so results do not depend on processing order.</summary>
    public sealed class IntegrationSource
    {
        public string SourceId { get; set; }
        public string Name { get; set; }
        public string DrawingPath { get; set; }
        public string CoordinateSystem { get; set; }
        public string HorizontalUnit { get; set; }
        public string VerticalUnit { get; set; }
        public string VerticalDatum { get; set; }
        public double UnitsPerFoot { get; set; }
        public CompareDataset Dataset { get; set; }

        public IntegrationSource() { UnitsPerFoot = 1.0; }
    }

    /// <summary>The disposition of one source feature, with the direct evidence behind it and
    /// its provenance, so every retained, suppressed and unresolved feature is accounted for.</summary>
    public sealed class FeatureVerdict
    {
        public string SourceId { get; set; }
        public CompareFeature Feature { get; set; }
        public IntegrationDisposition Disposition { get; set; }
        /// <summary>The retained feature this one directly duplicates (its Key). Suppression requires
        /// a direct edge to THIS retained feature -- never a transitive chain.</summary>
        public string RepresentativeKey { get; set; }
        public double Evidence { get; set; }
        public string Reason { get; set; }
        /// <summary>Retained, but coincident with another retained feature without confident evidence
        /// they are the same (an unresolved conflict). Kept in the drawing so a surveyor can judge it,
        /// but flagged: BUILD places it on a distinct review layer and keeps it out of the surface,
        /// so an unresolved conflict can never silently contribute to a surface. Always surface-
        /// ineligible.</summary>
        public bool Conflicted { get; set; }
        /// <summary>Surface eligibility is tracked HERE, independently of plot/nonplot: a suppressed
        /// duplicate is surface-ineligible so it cannot contribute duplicate surface data, but nonplot
        /// status alone never decides this.</summary>
        public bool SurfaceEligible { get; set; }
        /// <summary>Lines only: the stations (in feet from the feature start) that duplicate retained
        /// linework and are therefore suppressed. Empty for a fully retained or fully suppressed line.</summary>
        public List<CoverageInterval> SuppressedIntervals { get; set; }
        /// <summary>Lines only: the unique stations kept plotting (the extensions beyond the overlap).</summary>
        public List<CoverageInterval> RetainedIntervals { get; set; }

        public string Key { get { return (SourceId ?? string.Empty) + "|" + (Feature != null ? Feature.Handle : string.Empty); } }

        public FeatureVerdict()
        {
            SuppressedIntervals = new List<CoverageInterval>();
            RetainedIntervals = new List<CoverageInterval>();
            SurfaceEligible = true;
        }
    }

    /// <summary>An item a person must resolve -- flagged, never auto-suppressed.</summary>
    public sealed class IntegrationReviewItem
    {
        public string Kind { get; set; }
        public string SourceId { get; set; }
        public string Handle { get; set; }
        public string OtherSourceId { get; set; }
        public string OtherHandle { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>Every original point number that maps to one retained point, so no point number is
    /// lost when duplicates on different numbers are consolidated.</summary>
    public sealed class PointNumberRecord
    {
        public string RetainedKey { get; set; }
        public long? RetainedNumber { get; set; }
        /// <summary>"sourceId:number@handle" for the retained point and every suppressed duplicate.</summary>
        public List<string> Members { get; set; }

        public PointNumberRecord() { Members = new List<string>(); }
    }

    public sealed class IntegrationSummary
    {
        public int Sources { get; set; }
        public int TotalFeatures { get; set; }
        public int Retained { get; set; }
        public int Suppressed { get; set; }
        public int Review { get; set; }
        /// <summary>Retained features flagged as unresolved conflicts (surface-excluded, on the review layer).</summary>
        public int Conflicted { get; set; }
        public int RetainedPoints { get; set; }
        public int RetainedLines { get; set; }
        public int SuppressedPoints { get; set; }
        public int PartialLines { get; set; }
        public int PointNumberCollisions { get; set; }
        public int CoordinateMismatches { get; set; }
        /// <summary>Review breakdown (item 11): individual conflict pairs, the distinct features those
        /// pairs touch, and how many pairs are within one drawing vs across different sources. With the
        /// default cross-source-only matching, InternalReviewPairs should be 0.</summary>
        public int ReviewPairs { get; set; }
        public int ReviewUniqueFeatures { get; set; }
        public int InternalReviewPairs { get; set; }
        public int CrossSourceReviewPairs { get; set; }
        public double FootageSuppressed { get; set; }
        public double FootageRetained { get; set; }

        /// <summary>Every source feature is in exactly one disposition: the accounting balances.</summary>
        public bool Balances { get { return Retained + Suppressed + Review == TotalFeatures; } }
    }

    public sealed class IntegrationResult
    {
        public List<FeatureVerdict> Verdicts { get; set; }
        public List<IntegrationReviewItem> Review { get; set; }
        public List<PointNumberRecord> PointNumbers { get; set; }
        public List<string> CoordinateIssues { get; set; }

        public IntegrationResult()
        {
            Verdicts = new List<FeatureVerdict>();
            Review = new List<IntegrationReviewItem>();
            PointNumbers = new List<PointNumberRecord>();
            CoordinateIssues = new List<string>();
        }

        public FeatureVerdict Find(string sourceId, string handle)
        {
            foreach (var v in Verdicts)
                if (v.SourceId == sourceId && v.Feature != null && v.Feature.Handle == handle) return v;
            return null;
        }

        public IntegrationSummary Summarize(double unitsPerFoot)
        {
            var upf = unitsPerFoot <= 0 ? 1.0 : unitsPerFoot;
            var s = new IntegrationSummary { TotalFeatures = Verdicts.Count, CoordinateMismatches = CoordinateIssues.Count };
            var sources = new HashSet<string>();
            foreach (var v in Verdicts)
            {
                if (!string.IsNullOrEmpty(v.SourceId)) sources.Add(v.SourceId);
                if (v.Conflicted) s.Conflicted++;
                var isLine = v.Feature != null && v.Feature.Kind == FeatureKind.Line;
                switch (v.Disposition)
                {
                    case IntegrationDisposition.Retained:
                        s.Retained++;
                        if (isLine) s.RetainedLines++; else if (v.Feature != null && v.Feature.Kind == FeatureKind.Point) s.RetainedPoints++;
                        break;
                    case IntegrationDisposition.Suppressed:
                        s.Suppressed++;
                        if (isLine) { if (v.RetainedIntervals.Count > 0) s.PartialLines++; }
                        else if (v.Feature != null && v.Feature.Kind == FeatureKind.Point) s.SuppressedPoints++;
                        break;
                    case IntegrationDisposition.Review:
                        s.Review++;
                        break;
                }
                foreach (var iv in v.SuppressedIntervals) s.FootageSuppressed += (iv.End - iv.Start) / upf;
                foreach (var iv in v.RetainedIntervals) s.FootageRetained += (iv.End - iv.Start) / upf;
            }
            s.Sources = sources.Count;
            s.PointNumberCollisions = 0;
            s.ReviewPairs = Review.Count;
            var affected = new HashSet<string>();
            foreach (var ri in Review)
            {
                if (ri.Kind == "point-number-collision") s.PointNumberCollisions++;
                var internalPair = !string.IsNullOrEmpty(ri.OtherSourceId) && string.Equals(ri.SourceId, ri.OtherSourceId, System.StringComparison.OrdinalIgnoreCase);
                if (internalPair) s.InternalReviewPairs++; else s.CrossSourceReviewPairs++;
                if (!string.IsNullOrEmpty(ri.Handle)) affected.Add((ri.SourceId ?? "") + "|" + ri.Handle);
                if (!string.IsNullOrEmpty(ri.OtherHandle)) affected.Add((ri.OtherSourceId ?? "") + "|" + ri.OtherHandle);
            }
            s.ReviewUniqueFeatures = affected.Count;
            return s;
        }
    }
}
