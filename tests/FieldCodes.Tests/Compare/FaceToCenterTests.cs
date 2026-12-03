using FieldCodes.Compare;

namespace FieldCodes.Tests;

/// <summary>
/// Face-to-center matching for circular features (poles, trees, hydrants) surveyed at the face
/// while the consultant marks the centre. A configured face offset widens the clean-match distance
/// by the expected radial offset; competing candidates inside that distance go to review instead of
/// auto-matching the nearest. Categories without a face offset are unaffected.
/// </summary>
public sealed class FaceToCenterTests
{
    private static CompareProfile PoleProfile(double faceOffset)
    {
        var p = CF.Profile();
        p.Category("UTILITY-POLE").FaceOffsetFeet = faceOffset;
        return p;
    }

    [Fact]
    public void WithoutAFaceOffsetAnOffsetPoleIsADiscrepancy()
    {
        // Our pole face vs their centre, 1.8 ft apart: within the 2 ft search but beyond the
        // 0.5 ft clean-match tolerance -> Discrepancy (keeps plotting).
        var s = CF.Survey(); s.Add(CF.Cogo("S1", "PP 5", 10, 10, 0, "V-UTIL-POWR-POLE"));
        var c = CF.Consultant(); c.Add(CF.Block("C1", "V-UTIL-POWR-POLE", "POLE", 11.8, 10));
        Assert.Equal(MatchStatus.Discrepancy, CF.R(CF.Run(s, c), "S1").Status);
    }

    [Fact]
    public void AFaceOffsetTurnsTheSameOffsetIntoACleanMatch()
    {
        var s = CF.Survey(); s.Add(CF.Cogo("S1", "PP 5", 10, 10, 0, "V-UTIL-POWR-POLE"));
        var c = CF.Consultant(); c.Add(CF.Block("C1", "V-UTIL-POWR-POLE", "POLE", 11.8, 10));
        Assert.Equal(MatchStatus.Matched, CF.R(CF.Run(s, c, PoleProfile(2.0)), "S1").Status);
    }

    [Fact]
    public void CompetingCandidatesWithinTheFaceToleranceGoToReview()
    {
        var s = CF.Survey(); s.Add(CF.Cogo("S1", "PP 5", 10, 10, 0, "V-UTIL-POWR-POLE"));
        var c = CF.Consultant();
        c.Add(CF.Block("C1", "V-UTIL-POWR-POLE", "POLE", 10.4, 10));
        c.Add(CF.Block("C2", "V-UTIL-POWR-POLE", "POLE", 11.5, 10));
        Assert.Equal(MatchStatus.NeedsReview, CF.R(CF.Run(s, c, PoleProfile(2.0)), "S1").Status);
    }

    [Fact]
    public void NonCircularCategoriesAreUnaffectedByTheFeature()
    {
        // A manhole category has no face offset, so a 1.8 ft offset stays a Discrepancy as before.
        var s = CF.Survey(); s.Add(CF.Cogo("S1", "SDMH 101", 10, 10, 0));
        var c = CF.Consultant(); c.Add(CF.Block("C1", "E-STRM-MH", "STMH", 11.8, 10));
        Assert.Equal(MatchStatus.Discrepancy, CF.R(CF.Run(s, c), "S1").Status);
    }
}
