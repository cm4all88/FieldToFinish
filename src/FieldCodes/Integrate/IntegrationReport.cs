using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FieldCodes.Integrate
{
    /// <summary>Plain-text accounting report + review queue for an integration run. Every source
    /// feature is accounted for (retained, suppressed with its representative, or unresolved), with
    /// the point-number cross-reference so no original number is lost.</summary>
    public static class IntegrationReport
    {
        public static string Summary(IntegrationResult result, double unitsPerFoot)
        {
            var s = result.Summarize(unitsPerFoot);
            var lines = new List<string>();
            lines.Add(string.Format(CultureInfo.InvariantCulture, "FTFINTEGRATE: {0} source(s), {1} features", s.Sources, s.TotalFeatures));
            lines.Add(string.Format(CultureInfo.InvariantCulture, "  retained    {0}  (points {1}, lines {2})", s.Retained, s.RetainedPoints, s.RetainedLines));
            lines.Add(string.Format(CultureInfo.InvariantCulture, "  suppressed  {0}  (points {1}, partial lines {2})", s.Suppressed, s.SuppressedPoints, s.PartialLines));
            lines.Add(string.Format(CultureInfo.InvariantCulture, "  review      {0}  (incl. {1} point-number collision(s))", s.Review, s.PointNumberCollisions));
            lines.Add(string.Format(CultureInfo.InvariantCulture, "  linear footage: suppressed {0:0.0} ft, unique retained {1:0.0} ft", s.FootageSuppressed, s.FootageRetained));
            lines.Add(string.Format(CultureInfo.InvariantCulture, "  accounting balances: {0}", s.Balances ? "yes" : "NO -- investigate"));
            if (result.CoordinateIssues.Count > 0)
            {
                lines.Add("  COORDINATE ISSUES:");
                foreach (var ci in result.CoordinateIssues) lines.Add("    - " + ci);
            }
            return string.Join("\n", lines);
        }

        public static string ReviewQueue(IntegrationResult result)
        {
            var lines = new List<string> { "Review queue (" + result.Review.Count + " item(s)) -- left plotting, nothing suppressed:" };
            foreach (var r in result.Review.OrderBy(x => x.Kind))
                lines.Add(string.Format("  [{0}] {1}|{2} vs {3}|{4}: {5}", r.Kind, r.SourceId, r.Handle, r.OtherSourceId, r.OtherHandle, r.Detail));
            return string.Join("\n", lines);
        }

        public static string CrossReference(IntegrationResult result)
        {
            var lines = new List<string> { "Point-number cross-reference (retained <= folded duplicates):" };
            foreach (var p in result.PointNumbers)
                lines.Add(string.Format("  {0} (№ {1}) <= {2}", p.RetainedKey, p.RetainedNumber.HasValue ? p.RetainedNumber.Value.ToString(CultureInfo.InvariantCulture) : "(none)", string.Join(", ", p.Members)));
            return string.Join("\n", lines);
        }
    }
}
