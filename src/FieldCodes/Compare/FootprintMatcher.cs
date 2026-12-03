using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FieldCodes.Compare
{
    /// <summary>
    /// Compares a corner-surveyed structure (a vault, cabinet, handhole...) as ONE footprint
    /// against the consultant's single point or block for the same place. A clean footprint whose
    /// consultant equivalent sits inside it, on its perimeter, or at its centroid is one Matched
    /// result that carries every member entity; the whole structure then goes nonplot together.
    /// Anything the grouping could not resolve confidently (too few/collinear corners, corners that
    /// could be more than one structure) is one NeedsReview result and is never auto-suppressed.
    /// Nothing here draws or moves anything -- it only decides, over the extracted survey/consultant
    /// data, exactly like the point and line matchers.
    /// </summary>
    public static class FootprintMatcher
    {
        /// <summary>Builds the single result for a footprint structure. <paramref name="members"/>
        /// are the survey features (already filtered to readable, non-ignored) that make up the
        /// structure; <paramref name="primary"/> is the representative whose handle, source layer
        /// and fingerprint the result (and any review decision) are keyed on.</summary>
        public static FeatureResult Match(FootprintGroup group, CompareFeature primary, List<CompareFeature> members, bool hadReadProblem, MatchContext ctx)
        {
            var profile = ctx.Profile;
            var r = FeatureResult.From(primary);
            r.IsFootprintGroup = true;
            r.Location = group.Centroid;
            r.GroupMemberHandles = members.Select(m => m.Handle).Where(h => !string.IsNullOrEmpty(h)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var structure = members.Count + " survey entit" + (members.Count == 1 ? "y" : "ies") + " surveyed as one " + Name(ctx, primary.Class.Category);

            // A structure we could not fully read is never auto-suppressed.
            if (hadReadProblem)
            {
                r.Status = MatchStatus.NeedsReview;
                r.Confidence = 0.2;
                r.Note(structure + ": part of it could not be read, so it is left for a person to resolve");
                return r;
            }

            // The grouping was not confident this is one structure: review, never suppress.
            if (group.Quality != FootprintQuality.Clean)
            {
                r.Status = MatchStatus.NeedsReview;
                r.Confidence = 0.3;
                r.Note(structure + "; grouping needs review" + (string.IsNullOrEmpty(group.Note) ? string.Empty : ": " + group.Note));
                return r;
            }

            if (ctx.IsOutsideLimits(group.Centroid))
            {
                r.Status = MatchStatus.Excluded;
                r.Confidence = 1.0;
                r.Note("outside the comparison limits");
                return r;
            }

            var perimeterTol = ctx.Feet(profile.Footprint.PerimeterToleranceFeet);
            var centroidTol = ctx.Feet(profile.Footprint.CentroidToleranceFeet);
            var reach = Math.Max(perimeterTol, centroidTol);
            var box = (group.Polygon != null && group.Polygon.Count > 0 ? Box2.Of(group.Polygon) : Box2.Of(group.Centroid)).Expand(reach);

            var hits = ctx.ConsultantPoints.QueryFeatures(box)
                .Where(c => c.Class != null && !c.Class.IsUnknown && !profile.IsIgnored(c) && group.MatchesPoint(c.Position, perimeterTol, centroidTol))
                .Select(c => new { Feature = c, Distance = c.Position.DistanceTo(group.Centroid) })
                .OrderBy(x => x.Distance)
                .ToList();

            var same = hits.Where(x => string.Equals(x.Feature.Class.Category, primary.Class.Category, StringComparison.OrdinalIgnoreCase)).ToList();
            var sameSystem = hits.Where(x => !string.Equals(x.Feature.Class.Category, primary.Class.Category, StringComparison.OrdinalIgnoreCase)
                                             && string.Equals(x.Feature.Class.System, primary.Class.System, StringComparison.OrdinalIgnoreCase)).ToList();

            if (same.Count > 0)
            {
                // Two consultant points inside one footprint is not a clean one-to-one match: a
                // person decides which (or whether the footprint is really two structures).
                if (same.Count >= 2)
                {
                    r.Status = MatchStatus.NeedsReview;
                    r.Confidence = 0.4;
                    foreach (var h in same) { r.MatchedIds.Add(h.Feature.Id); r.MatchedHandles.Add(PointMatcher.HandleOf(h.Feature)); }
                    r.HorizontalOffset = same[0].Distance;
                    r.Note(string.Format(CultureInfo.InvariantCulture, "{0}: the consultant shows {1} {2} inside this footprint; confirm which represents it", structure, same.Count, Name(ctx, primary.Class.Category)));
                    return r;
                }

                var best = same[0];
                r.Status = MatchStatus.Matched;
                r.MatchedIds.Add(best.Feature.Id);
                r.MatchedHandles.Add(PointMatcher.HandleOf(best.Feature));
                r.HorizontalOffset = best.Distance;
                var confidence = Math.Min(primary.Class.Confidence, best.Feature.Class.Confidence);
                if (primary.Class.Conflict) { confidence = Math.Min(confidence, 0.5); r.Note("our classification is uncertain: " + primary.Class.Evidence); }
                if (best.Feature.Class.Conflict) { confidence = Math.Min(confidence, 0.5); r.Note("their classification is uncertain: " + best.Feature.Class.Evidence); }
                r.Confidence = confidence;
                r.Note(string.Format(CultureInfo.InvariantCulture, "{0} the consultant shows as a single {1}; all its survey entities go nonplot together", structure, Name(ctx, primary.Class.Category)));
                if (r.Confidence < profile.Tolerances.AutoAcceptConfidence) r.Note("below the automatic acceptance confidence");
                return r;
            }

            if (sameSystem.Count > 0)
            {
                var near = sameSystem[0];
                r.Status = MatchStatus.NeedsReview;
                r.Confidence = 0.4;
                r.MatchedIds.Add(near.Feature.Id);
                r.MatchedHandles.Add(PointMatcher.HandleOf(near.Feature));
                r.HorizontalOffset = near.Distance;
                r.Note(string.Format(CultureInfo.InvariantCulture, "{0}; the consultant shows a {1} at this place: same system, different type", structure, Name(ctx, near.Feature.Class.Category)));
                return r;
            }

            if (ctx.ConsultantIncomplete)
            {
                r.Status = MatchStatus.NotEvaluated;
                r.Confidence = 0;
                r.Note(structure + "; consultant data is incomplete (an external reference did not load), so absence proves nothing");
                return r;
            }

            r.Status = MatchStatus.Missing;
            r.Confidence = Math.Max(0.6, primary.Class.Confidence);
            r.Note(structure + "; the consultant base map does not show it, so it keeps plotting");
            return r;
        }

        private static string Name(MatchContext ctx, string category)
        {
            var c = ctx.Profile.Category(category);
            return c != null ? c.Name : category;
        }
    }
}
