using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FieldCodes.Compare
{
    /// <summary>
    /// Point features: the nearest consultant feature of the SAME category within the
    /// category's tolerance is the same object. A nearby feature of another type in the
    /// same system (catch basin where we shot a manhole) is a question for review, never
    /// a match; a different system (sanitary against storm) is not a candidate at all.
    /// </summary>
    public static class PointMatcher
    {
        public static FeatureResult Match(CompareFeature s, MatchContext ctx)
        {
            var r = FeatureResult.From(s);
            var profile = ctx.Profile;
            // Geometry-first for an unmapped feature: an unknown layer never stops comparison, but
            // an unknown feature is never auto-suppressed. It is matched by spatial coincidence and
            // shared identifying evidence, raised for review when that evidence agrees, and left
            // plotting quietly when nothing of the consultant's coincides.
            if (s.Class != null && s.Class.IsUnknown) return MatchUnknownPoint(s, ctx);
            var category = profile.Category(s.Class.Category);
            // Face-to-center: some features are surveyed at the face (a pole, tree, hydrant) while
            // the consultant marks the centre, so the two sit about one radius apart. When the
            // category configures a face offset, widen the search and clean-match distances by it.
            // We never move our point or guess a direction -- the acceptance is symmetric.
            var isCircular = category != null && category.FaceOffsetFeet.HasValue;
            var faceOffset = isCircular ? ctx.Feet(category.FaceOffsetFeet.Value) : 0.0;
            var tol = ctx.Feet(profile.PointTolerance(category)) + faceOffset;
            var elevTol = ctx.Feet(profile.ElevationTolerance(category));

            if (ctx.IsOutsideLimits(s.Position))
            {
                r.Status = MatchStatus.Excluded;
                r.Confidence = 1.0;
                r.Note("outside the comparison limits");
                return r;
            }

            var nearby = ctx.ConsultantPoints.QueryFeatures(Box2.Of(s.Position).Expand(tol))
                .Select(c => new { Feature = c, Distance = c.Position.DistanceTo(s.Position) })
                .Where(x => x.Distance <= tol)
                .OrderBy(x => x.Distance)
                .ToList();

            var same = nearby.Where(x => !x.Feature.Class.IsUnknown && string.Equals(x.Feature.Class.Category, s.Class.Category, StringComparison.OrdinalIgnoreCase)).ToList();
            var sameSystem = nearby.Where(x => !x.Feature.Class.IsUnknown && !string.Equals(x.Feature.Class.Category, s.Class.Category, StringComparison.OrdinalIgnoreCase)
                                                && string.Equals(x.Feature.Class.System, s.Class.System, StringComparison.OrdinalIgnoreCase)).ToList();
            var unknown = nearby.Where(x => x.Feature.Class.IsUnknown).ToList();
            var other = nearby.Where(x => !x.Feature.Class.IsUnknown && !string.Equals(x.Feature.Class.System, s.Class.System, StringComparison.OrdinalIgnoreCase)).ToList();

            if (same.Count > 0)
            {
                // A widened face-to-center tolerance can admit more than one candidate. Rather than
                // accept the nearest, flag the competition for a person to resolve.
                if (isCircular && same.Count >= 2 && same[1].Distance <= tol)
                {
                    r.Status = MatchStatus.NeedsReview;
                    r.Confidence = 0.4;
                    r.MatchedIds.Add(same[0].Feature.Id);
                    r.MatchedHandles.Add(HandleOf(same[0].Feature));
                    r.HorizontalOffset = same[0].Distance;
                    r.Note(string.Format(CultureInfo.InvariantCulture,
                        "{0} consultant {1} within the face-to-center tolerance ({2:0.00} and {3:0.00} ft away); competing candidates -- confirm the right one",
                        same.Count, category != null ? category.Name : s.Class.Category,
                        same[0].Distance / ctx.UnitsPerFoot, same[1].Distance / ctx.UnitsPerFoot));
                    return r;
                }
                var best = same[0];
                r.Status = MatchStatus.Matched;
                r.MatchedIds.Add(best.Feature.Id);
                r.MatchedHandles.Add(HandleOf(best.Feature));
                r.HorizontalOffset = best.Distance;

                var confidence = Math.Min(s.Class.Confidence, best.Feature.Class.Confidence);
                if (best.Distance > tol * 0.5) { confidence = Math.Min(confidence, 0.8); }
                if (best.Distance > tol * profile.Tolerances.ReviewOffsetFraction)
                {
                    confidence = Math.Min(confidence, 0.6);
                    r.Note(string.Format(CultureInfo.InvariantCulture, "{0:0.00} ft apart, close to the {1:0.0} ft tolerance", best.Distance / ctx.UnitsPerFoot, tol / ctx.UnitsPerFoot));
                }
                if (s.Class.Conflict) { confidence = Math.Min(confidence, 0.5); r.Note("our classification is uncertain: " + s.Class.Evidence); }
                if (best.Feature.Class.Conflict) { confidence = Math.Min(confidence, 0.5); r.Note("their classification is uncertain: " + best.Feature.Class.Evidence); }
                if (same.Count > 1)
                    r.Note(string.Format(CultureInfo.InvariantCulture, "{0} consultant {1} within tolerance (nearest used)", same.Count, category != null ? category.Name : s.Class.Category));

                // Beyond the discrepancy tolerance it is the same feature in a different
                // place: ours keeps plotting, is clouded in the drawing and listed in the report.
                var discrepancyTol = ctx.Feet(profile.PointDiscrepancyTolerance(category)) + faceOffset;
                if (best.Distance > discrepancyTol)
                {
                    r.Status = MatchStatus.Discrepancy;
                    r.Note(string.Format(CultureInfo.InvariantCulture, "{0:0.00} ft from the consultant {1}, more than the {2:0.00} ft tolerance",
                        best.Distance / ctx.UnitsPerFoot, category != null ? category.Name : s.Class.Category, discrepancyTol / ctx.UnitsPerFoot));
                }

                // Elevations compare when both are real: a block inserted at Z=0 carries no
                // elevation of its own, but a rim in its attributes or a label beside it does.
                var dz = ElevationDifference(s, best.Feature, ctx);
                if (dz.HasValue)
                {
                    r.VerticalDifference = dz.Value;
                    if (Math.Abs(dz.Value) > elevTol)
                    {
                        r.Status = MatchStatus.Discrepancy;
                        r.Note(string.Format(CultureInfo.InvariantCulture, "elevation differs by {0:0.00} ft: ours {1:0.00}, theirs {2:0.00} (tolerance {3:0.00} ft)",
                            dz.Value, RealElevation(s, ctx).Value, RealElevation(best.Feature, ctx).Value, elevTol / ctx.UnitsPerFoot));
                    }
                }

                // Facts carried by our block's attributes (a rim in an attribute) that the
                // consultant does not show anywhere at this feature are information that
                // would vanish with the block: a person decides.
                var missingFacts = MissingValueFacts(s, best.Feature, ctx);
                if (missingFacts.Count > 0 && r.Status == MatchStatus.Matched)
                {
                    r.Status = MatchStatus.NeedsReview;
                    r.Note("our attributes carry " + string.Join(", ", missingFacts.ToArray()) + " that the consultant does not show");
                }

                r.Confidence = confidence;
                if (r.Status == MatchStatus.Matched && confidence < profile.Tolerances.AutoAcceptConfidence)
                    r.Note("below the automatic acceptance confidence");
                return r;
            }

            if (sameSystem.Count > 0)
            {
                var near = sameSystem[0];
                r.Status = MatchStatus.NeedsReview;
                r.Confidence = 0.4;
                r.MatchedIds.Add(near.Feature.Id);
                r.MatchedHandles.Add(HandleOf(near.Feature));
                r.HorizontalOffset = near.Distance;
                r.Note(string.Format(CultureInfo.InvariantCulture, "consultant shows a {0} {1:0.00} ft away: same system, different type",
                    NameOf(ctx, near.Feature), near.Distance / ctx.UnitsPerFoot));
                return r;
            }

            if (unknown.Count > 0)
            {
                // Geometry-first: our feature IS a recognised utility, and the consultant shows an
                // object at effectively the same point. The consultant object is not classified
                // (its code/layer isn't in the profile), but its own layer or code usually names the
                // utility system (V-STRM-PNT, SDCB -> STORM). When that system matches ours, it is
                // the consultant's equivalent of our feature -- treat it as the same object and
                // suppress ours, with no profile mapping required. No system evidence -> we cannot be
                // sure, so review. This never asks the user to "map a layer".
                var near = unknown[0];
                r.MatchedIds.Add(near.Feature.Id);
                r.MatchedHandles.Add(HandleOf(near.Feature));
                r.HorizontalOffset = near.Distance;
                var hint = FeatureClassifier.SystemHint(near.Feature);
                var corroborated = (!string.IsNullOrEmpty(hint) && string.Equals(hint, s.Class.System, StringComparison.OrdinalIgnoreCase))
                                   || FeatureClassifier.ShareIdentity(s, near.Feature);
                var discrepancyTol = ctx.Feet(profile.PointDiscrepancyTolerance(category));
                var catName = category != null ? category.Name : s.Class.Category;
                if (corroborated && near.Distance <= discrepancyTol)
                {
                    r.Status = MatchStatus.Matched;
                    r.Confidence = Math.Min(s.Class.Confidence, 0.8);
                    r.Note(string.Format(CultureInfo.InvariantCulture,
                        "consultant shows a {0} object {1:0.00} ft away on {2} (not mapped, but the same {3} feature by location and system); suppressed as redundant",
                        string.IsNullOrEmpty(hint) ? s.Class.System : hint, near.Distance / ctx.UnitsPerFoot, near.Feature.Layer ?? "its layer", catName));
                    return r;
                }
                if (corroborated)
                {
                    r.Status = MatchStatus.Discrepancy;
                    r.Confidence = 0.6;
                    r.Note(string.Format(CultureInfo.InvariantCulture,
                        "consultant shows the same {0} feature {1:0.00} ft away, beyond the {2:0.00} ft tolerance; left plotting and flagged",
                        catName, near.Distance / ctx.UnitsPerFoot, discrepancyTol / ctx.UnitsPerFoot));
                    return r;
                }
                r.Status = MatchStatus.NeedsReview;
                r.Confidence = 0.4;
                r.Note(string.Format(CultureInfo.InvariantCulture,
                    "a consultant object is {0:0.00} ft away ({1}) but is unclassified and its system is unclear; confirm whether it is the same feature",
                    near.Distance / ctx.UnitsPerFoot, near.Feature.Describe()));
                return r;
            }

            if (ctx.ConsultantIncomplete)
            {
                r.Status = MatchStatus.NotEvaluated;
                r.Confidence = 0;
                r.Note("consultant data is incomplete (an external reference did not load), so absence proves nothing");
                return r;
            }

            r.Status = MatchStatus.Missing;
            r.Confidence = Math.Max(0.6, s.Class.Confidence);
            if (other.Count > 0)
                r.Note(string.Format(CultureInfo.InvariantCulture, "a {0} is {1:0.00} ft away but belongs to a different system; not treated as the same object",
                    NameOf(ctx, other[0].Feature), other[0].Distance / ctx.UnitsPerFoot));
            return r;
        }

        /// <summary>An unmapped point feature, compared geometry-first. Never auto-suppressed:
        /// a coincident consultant object that shares identifying text is raised for review; a
        /// coincident object with nothing in common, or no coincident object at all, leaves ours
        /// plotting without noise (so unrelated topography and supporting shots stay quiet).</summary>
        internal static FeatureResult MatchUnknownPoint(CompareFeature s, MatchContext ctx)
        {
            var r = FeatureResult.From(s);
            var profile = ctx.Profile;
            if (ctx.IsOutsideLimits(s.Position))
            {
                r.Status = MatchStatus.Excluded;
                r.Confidence = 1.0;
                r.Note("outside the comparison limits");
                return r;
            }
            var tol = ctx.Feet(profile.PointTolerance(null));
            var nearby = ctx.ConsultantPoints.QueryFeatures(Box2.Of(s.Position).Expand(tol))
                .Where(c => !profile.IsIgnored(c))
                .Select(c => new { Feature = c, Distance = c.Position.DistanceTo(s.Position) })
                .Where(x => x.Distance <= tol)
                .OrderBy(x => x.Distance)
                .ToList();

            if (nearby.Count == 0)
            {
                r.Status = MatchStatus.Excluded;
                r.OutOfScope = true;
                r.Confidence = 1.0;
                r.Note("layer not mapped and no consultant object coincides; left plotting");
                return r;
            }

            var shared = nearby.FirstOrDefault(x => FeatureClassifier.ShareIdentity(s, x.Feature));
            if (shared != null)
            {
                r.Status = MatchStatus.NeedsReview;
                r.Confidence = 0.35;
                r.MatchedIds.Add(shared.Feature.Id);
                r.MatchedHandles.Add(HandleOf(shared.Feature));
                r.HorizontalOffset = shared.Distance;
                var what = shared.Feature.Class != null && !shared.Feature.Class.IsUnknown ? NameOf(ctx, shared.Feature) : shared.Feature.Describe();
                r.Note(string.Format(CultureInfo.InvariantCulture,
                    "our layer '{0}' is not mapped, but a consultant {1} coincides {2:0.00} ft away and shares identifying text; confirm it is the same feature before suppressing",
                    s.Layer ?? string.Empty, what, shared.Distance / ctx.UnitsPerFoot));
                return r;
            }

            r.Status = MatchStatus.Excluded;
            r.OutOfScope = true;
            r.Confidence = 1.0;
            r.Note("layer not mapped; a consultant object is nearby but nothing links them; left plotting");
            return r;
        }

        internal static string HandleOf(CompareFeature f)
        {
            return string.IsNullOrEmpty(f.OwnerPath) ? f.Handle : f.OwnerPath + "|" + f.Handle;
        }

        internal static string NameOf(MatchContext ctx, CompareFeature f)
        {
            var c = ctx.Profile.Category(f.Class.Category);
            return c != null ? c.Name : f.Class.Category;
        }

        /// <summary>Signed difference (ours minus theirs) when both carry a real elevation.</summary>
        internal static double? ElevationDifference(CompareFeature s, CompareFeature c)
        {
            return ElevationDifference(s, c, null);
        }

        internal static double? ElevationDifference(CompareFeature s, CompareFeature c, MatchContext ctx)
        {
            var ours = RealElevation(s, ctx);
            var theirs = RealElevation(c, ctx);
            if (!ours.HasValue || !theirs.HasValue) return null;
            return ours.Value - theirs.Value;
        }

        /// <summary>An elevation worth comparing: the feature's own when it is real (not a
        /// block or point sitting at Z=0), else a RIM or ELEV fact from its attributes or,
        /// on the consultant side, from the labels associated with it.</summary>
        internal static double? RealElevation(CompareFeature f, MatchContext ctx)
        {
            if (f.Elevation.HasValue && !double.IsNaN(f.Elevation.Value) && Math.Abs(f.Elevation.Value) >= 0.01) return f.Elevation.Value;
            var facts = new List<AnnotationFact>(f.Facts ?? new List<AnnotationFact>());
            List<CompareFeature> labels;
            if (ctx != null && f.Source == CompareSource.Consultant && ctx.ConsultantAnnotationByFeature.TryGetValue(f.Id, out labels))
                foreach (var l in labels) if (l.Facts != null) facts.AddRange(l.Facts);
            foreach (var key in new[] { "RIM", "ELEV" })
                foreach (var fact in facts)
                    if (fact.Key == key && fact.Number.HasValue) return fact.Number.Value;
            return null;
        }

        private static List<string> MissingValueFacts(CompareFeature s, CompareFeature c, MatchContext ctx)
        {
            var missing = new List<string>();
            if (s.Facts == null) return missing;
            var theirs = new List<AnnotationFact>(c.Facts ?? new List<AnnotationFact>());
            List<CompareFeature> labels;
            if (ctx.ConsultantAnnotationByFeature.TryGetValue(c.Id, out labels))
                foreach (var l in labels) if (l.Facts != null) theirs.AddRange(l.Facts);
            foreach (var fact in s.Facts.Where(AnnotationParser.IsValueFact))
            {
                if (fact.Key == "ID") continue;   // identifiers differ between offices by design
                if (!theirs.Any(t => t.Key == fact.Key)) missing.Add(fact.ToString());
            }
            return missing;
        }
    }
}
