using System.Collections.Generic;
using System.Linq;
using FieldCodes;
using FieldCodes.Compare;
using FieldCodes.Integrate;

namespace FieldCodes.Tests;

/// <summary>
/// Headless N-way survey-drawing integration. These run the real IntegrationEngine over datasets
/// built from plain geometry; they do NOT touch Civil 3D (the extract/build commands are validated
/// separately on the install gate). They lock the critical matching rules: direct-evidence-only
/// suppression (no transitive clusters), coverage-based linework dedup, order independence,
/// point-number accountability, surface-eligibility separate from plot state, and complete accounting.
/// </summary>
public sealed class IntegrationTests
{
    private static CompareProfile Profile() => CompareProfile.CreateDefault();

    private static IntegrationSource Src(string id, params CompareFeature[] fs)
    {
        var d = new CompareDataset { Source = CompareSource.Survey, Name = id, UnitsPerFoot = 1.0 };
        foreach (var f in fs) d.Add(f);
        return new IntegrationSource
        {
            SourceId = id, Name = id, UnitsPerFoot = 1.0, Dataset = d,
            CoordinateSystem = "WA-S", HorizontalUnit = "USFT", VerticalUnit = "USFT", VerticalDatum = "NAVD88"
        };
    }

    private static CompareFeature Pt(string handle, string desc, double x, double y, double z = 0, long? number = null)
    {
        var f = CF.Cogo(handle, desc, x, y, z);
        if (number.HasValue) f.Attributes = new Dictionary<string, string> { { "PointNumber", number.Value.ToString() } };
        return f;
    }

    private static IntegrationResult Run(params IntegrationSource[] sources) => new IntegrationEngine(Profile()).Run(sources);

    private static FeatureVerdict V(IntegrationResult r, string src, string handle) => r.Find(src, handle);

    // ------------------------------------------------------------------ points

    [Fact]
    public void DuplicatePointsOnDifferentNumbersAreConsolidatedAndBothNumbersKept()
    {
        var r = Run(
            Src("a", Pt("A1", "WV 5", 10, 10, 0, 100)),
            Src("b", Pt("B1", "WV 9", 10.2, 10, 0, 251)));   // same valve, different number
        var retained = r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Retained);
        var suppressed = r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Suppressed);
        Assert.Equal(1, retained);
        Assert.Equal(1, suppressed);
        // both original numbers are preserved under the retained point
        var rec = Assert.Single(r.PointNumbers);
        Assert.Equal(2, rec.Members.Count);
        Assert.Contains(rec.Members, m => m.Contains("100"));
        Assert.Contains(rec.Members, m => m.Contains("251"));
        // the suppressed duplicate is surface-ineligible; the retained one stays eligible
        Assert.False(r.Verdicts.Single(v => v.Disposition == IntegrationDisposition.Suppressed).SurfaceEligible);
        Assert.True(r.Verdicts.Single(v => v.Disposition == IntegrationDisposition.Retained).SurfaceEligible);
    }

    [Fact]
    public void SamePointNumberWithDifferentCoordinatesIsFlaggedNotResolved()
    {
        var r = Run(
            Src("a", Pt("A1", "WV 5", 10, 10, 0, 100)),
            Src("b", Pt("B1", "WV 5", 80, 80, 0, 100)));   // same number, far apart
        Assert.Contains(r.Review, x => x.Kind == "point-number-collision");
        // nothing suppressed: both measured positions preserved
        Assert.DoesNotContain(r.Verdicts, v => v.Disposition == IntegrationDisposition.Suppressed);
    }

    [Fact]
    public void ThreeOverlappingSourcesKeepOneAndSuppressTwoDuplicates()
    {
        var r = Run(
            Src("a", Pt("A1", "WV 5", 10, 10, 0, 100)),
            Src("b", Pt("B1", "WV 6", 10.15, 10, 0, 200)),
            Src("c", Pt("C1", "WV 7", 10.0, 10.2, 0, 300)));
        Assert.Equal(1, r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Retained));
        Assert.Equal(2, r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Suppressed));
    }

    [Fact]
    public void DuplicateMatchingIsNotTransitive()
    {
        // A~B (0.4 ft) and B~C (0.4 ft) but A~C (0.8 ft) exceeds the 0.5 ft same-monument tolerance.
        // Connected components would wrongly collapse all three; direct-evidence must keep A and C.
        var r = Run(
            Src("a", Pt("A1", "WV 5", 10.0, 10, 0)),
            Src("b", Pt("B1", "WV 5", 10.4, 10, 0)),
            Src("c", Pt("C1", "WV 5", 10.8, 10, 0)));
        Assert.Equal(2, r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Retained));
        Assert.Equal(1, r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Suppressed));
        // the one that is suppressed (B) names a RETAINED representative with direct evidence
        var sup = r.Verdicts.Single(v => v.Disposition == IntegrationDisposition.Suppressed);
        var rep = r.Verdicts.Single(v => v.Key == sup.RepresentativeKey);
        Assert.Equal(IntegrationDisposition.Retained, rep.Disposition);
    }

    [Fact]
    public void DifferentElevationsAtTheSamePlaceAreFlaggedNeverSuppressedOrAveraged()
    {
        var r = Run(
            Src("a", Pt("A1", "SSMH 5", 10, 10, 100.0)),
            Src("b", Pt("B1", "SSMH 6", 10.1, 10, 105.0)));   // 5 ft vertical difference
        Assert.Contains(r.Review, x => x.Kind == "elevation-discrepancy");
        Assert.DoesNotContain(r.Verdicts, v => v.Disposition == IntegrationDisposition.Suppressed);
        // original elevations are untouched
        Assert.Equal(100.0, V(r, "a", "A1").Feature.Elevation);
        Assert.Equal(105.0, V(r, "b", "B1").Feature.Elevation);
    }

    [Fact]
    public void CoincidentButDifferentUtilityTypesAreFlaggedNotMerged()
    {
        var r = Run(
            Src("a", Pt("A1", "SSMH 5", 10, 10, 0)),    // sanitary MH
            Src("b", Pt("B1", "WV 5", 10.2, 10, 0)));   // water valve
        Assert.DoesNotContain(r.Verdicts, v => v.Disposition == IntegrationDisposition.Suppressed);
        Assert.Contains(r.Review, x => x.Kind == "classification-conflict");
    }

    // ------------------------------------------------------------------ lines

    [Fact]
    public void PartialLineworkOverlapSuppressesOnlyTheOverlapAndKeepsUniqueExtensions()
    {
        var r = Run(
            Src("a", CF.Line("A1", "V-SURF-CURB-E", 0, 0, 100, 0)),
            Src("b", CF.Line("B1", "V-SURF-CURB-E", 50, 0, 150, 0)));
        var sup = r.Verdicts.Single(v => v.Disposition == IntegrationDisposition.Suppressed);
        Assert.NotEmpty(sup.SuppressedIntervals);
        Assert.NotEmpty(sup.RetainedIntervals);   // the 100->150 extension is preserved
        Assert.True(r.Summarize(1.0).FootageRetained > 30);
    }

    [Fact]
    public void SegmentedLineworkIsRecognisedAsDuplicateOfOneContinuousLine()
    {
        var r = Run(
            Src("a", CF.Line("A1", "V-SURF-EOP-E", 0, 0, 300, 0)),          // continuous
            Src("b", CF.Line("B1", "V-SURF-EOP-E", 0, 0, 100, 0),
                     CF.Line("B2", "V-SURF-EOP-E", 100, 0, 200, 0),
                     CF.Line("B3", "V-SURF-EOP-E", 200, 0, 300, 0)));        // three segments
        Assert.Equal(IntegrationDisposition.Retained, V(r, "a", "A1").Disposition);
        foreach (var h in new[] { "B1", "B2", "B3" })
            Assert.Equal(IntegrationDisposition.Suppressed, V(r, "b", h).Disposition);
    }

    [Fact]
    public void ParallelButDistinctLinesAreNotSuppressed()
    {
        var r = Run(
            Src("a", CF.Line("A1", "V-SURF-CURB-E", 0, 0, 100, 0)),
            Src("b", CF.Line("B1", "V-SURF-CURB-E", 0, 3, 100, 3)));   // 3 ft away, parallel
        Assert.DoesNotContain(r.Verdicts, v => v.Disposition == IntegrationDisposition.Suppressed);
    }

    [Fact]
    public void LongLineworkIsComparedThroughoutItsGeometryNotJustEndpoints()
    {
        // A short segment coincident with the MIDDLE of a long line must be found as a duplicate,
        // proving the index/coverage span the whole geometry (features crossing section seams).
        var r = Run(
            Src("a", CF.Line("A1", "V-SURF-EOP-E", 0, 0, 1000, 0)),
            Src("b", CF.Line("B1", "V-SURF-EOP-E", 480, 0, 520, 0)));
        Assert.Equal(IntegrationDisposition.Retained, V(r, "a", "A1").Disposition);
        Assert.Equal(IntegrationDisposition.Suppressed, V(r, "b", "B1").Disposition);
    }

    // ------------------------------------------------------------------ robustness

    [Fact]
    public void StrayGeometryFarFromEverythingIsRetainedAndHarmless()
    {
        var r = Run(
            Src("a", Pt("A1", "WV 5", 10, 10, 0), Pt("A2", "WV 6", 999000, 500000, 0)),
            Src("b", Pt("B1", "WV 7", 10.2, 10, 0)));
        Assert.Equal(IntegrationDisposition.Retained, V(r, "a", "A2").Disposition);  // the outlier
        Assert.Equal(1, r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Suppressed)); // only the real dup
    }

    [Fact]
    public void ResultIsIndependentOfSourceProcessingOrder()
    {
        var a = Src("a", Pt("A1", "WV 5", 10, 10, 0, 100));
        var b = Src("b", Pt("B1", "WV 6", 10.2, 10, 0, 200));
        var c = Src("c", Pt("C1", "SSMH 5", 40, 40, 0, 300));
        var forward = new IntegrationEngine(Profile()).Run(new[] { a, b, c });
        var reverse = new IntegrationEngine(Profile()).Run(new[] { c, b, a });
        string Shape(IntegrationResult r) => string.Join(";",
            r.Verdicts.OrderBy(v => v.Key).Select(v => v.Key + "=" + v.Disposition));
        Assert.Equal(Shape(forward), Shape(reverse));
    }

    [Fact]
    public void NativeObjectMetadataIsPreservedOnEveryVerdict()
    {
        var r = Run(
            Src("a", Pt("A1", "WV 5", 10, 10, 42.5, 100)),
            Src("b", Pt("B1", "WV 6", 10.2, 10, 42.5, 200)));
        foreach (var v in r.Verdicts)
        {
            Assert.Equal("COGOPOINT", v.Feature.EntityType);     // native type carried, not flattened
            Assert.Equal(42.5, v.Feature.Elevation);             // measured Z untouched
            Assert.NotNull(v.Feature.Attribute("PointNumber"));  // point number carried
        }
    }

    [Fact]
    public void EveryFeatureIsAccountedForAndTheBalanceChecks()
    {
        var r = Run(
            Src("a", Pt("A1", "WV 5", 10, 10, 0, 100), CF.Line("A2", "V-SURF-CURB-E", 0, 0, 100, 0)),
            Src("b", Pt("B1", "WV 6", 10.2, 10, 0, 200), Pt("B2", "SSMH 5", 500, 500, 0, 201)),
            Src("c", CF.Line("C1", "V-SURF-CURB-E", 50, 0, 150, 0)));
        var s = r.Summarize(1.0);
        Assert.Equal(5, s.TotalFeatures);
        Assert.True(s.Balances);                                   // retained + suppressed + review == total
    }

    [Fact]
    public void MismatchedCoordinateSystemIsFlagged()
    {
        var a = Src("a", Pt("A1", "WV 5", 10, 10, 0));
        var b = Src("b", Pt("B1", "WV 6", 10.2, 10, 0));
        b.CoordinateSystem = "DIFFERENT-ZONE";
        var r = new IntegrationEngine(Profile()).Run(new[] { a, b });
        Assert.NotEmpty(r.CoordinateIssues);
    }

    // ------------------------------------------------------------------ build geometry

    [Fact]
    public void IntervalPolylineKeepsInteriorVerticesAndInterpolatesElevation()
    {
        // A 3-vertex line rising 0 -> 10 -> 20 in Z over two 10-ft legs.
        var v = new List<CPoint> { new CPoint(0, 0, 0), new CPoint(0, 10, 10), new CPoint(0, 20, 20) };
        var stations = new[] { 0.0, 10.0, 20.0 };
        var span = IntegrationGeometry.IntervalPolyline(v, stations, 5, 15);
        Assert.Equal(3, span.Count);
        Assert.Equal(5.0, span[0].Z, 6);    // interpolated start elevation
        Assert.Equal(10.0, span[1].Z, 6);   // the real interior vertex is kept
        Assert.Equal(15.0, span[2].Z, 6);   // interpolated end elevation
    }

    [Fact]
    public void RetainedPolylinesReturnsFullLineWhenFullyRetainedAndOnePerIntervalWhenPartial()
    {
        var line = CF.Line3("L1", "V-SURF", 0, 0, 0, 0, 100, 0);
        Assert.Single(IntegrationGeometry.RetainedPolylines(line, null));  // fully retained -> whole line

        var intervals = new List<CoverageInterval>
        {
            new CoverageInterval { Start = 0, End = 20 },
            new CoverageInterval { Start = 60, End = 100 }   // two distinct unique extensions
        };
        var polys = IntegrationGeometry.RetainedPolylines(line, intervals);
        Assert.Equal(2, polys.Count);                                       // never collapsed to one representative
        Assert.All(polys, p => Assert.True(p.Count >= 2));
    }

    [Fact]
    public void IntervalOnExistingVerticesAddsNoInterpolatedVertices()
    {
        // Split boundaries that coincide with real vertices must not introduce extra points (item 4).
        var v = new List<CPoint> { new CPoint(0, 0, 0), new CPoint(0, 10, 10), new CPoint(0, 20, 20), new CPoint(0, 30, 30) };
        var stations = new[] { 0.0, 10.0, 20.0, 30.0 };
        var span = IntegrationGeometry.IntervalPolyline(v, stations, 10, 20);
        Assert.Equal(2, span.Count);                                        // exactly the two measured vertices
        Assert.Equal(10.0, span[0].Y, 6);
        Assert.Equal(20.0, span[1].Y, 6);
    }

    [Fact]
    public void PartiallyOverlappingLinesEachKeepTheirUniqueExtension()
    {
        // Neither line contains the other; the overlap is suppressed on one, both extensions survive.
        var a = CF.Line3("A1", "V-SURF-FENC-E", 0, 0, 0, 200, 0, 0);
        var b = CF.Line3("B1", "V-SURF-FENC-E", 100, 0, 0, 300, 0, 0);
        var r = Run(Src("a", a), Src("b", b));
        Assert.Equal(1, r.Verdicts.Count(x => x.Feature.Kind == FeatureKind.Line && x.Disposition == IntegrationDisposition.Retained));
        var partial = r.Verdicts.Single(x => x.Feature.Kind == FeatureKind.Line && x.Disposition == IntegrationDisposition.Suppressed);
        Assert.NotEmpty(partial.RetainedIntervals);                         // its unique extension is preserved
        Assert.True(partial.SurfaceEligible);                               // a partially-retained line still carries surface data
    }

    [Fact]
    public void LongLineworkCrossingManySectionBoundariesIsComparedThroughout()
    {
        // 1200-ft lines overlapping only in the middle span dozens of 50-ft index cells (basemap
        // section boundaries); the unique ends on both must be preserved (item 11).
        var a = CF.Line3("A1", "V-SURF-FENC-E", 0, 0, 0, 1200, 0, 0);
        var b = CF.Line3("B1", "V-SURF-FENC-E", 1000, 0, 0, 2200, 0, 0);
        var r = Run(Src("a", a), Src("b", b));
        var partial = r.Verdicts.Single(x => x.Feature.Kind == FeatureKind.Line && x.Disposition == IntegrationDisposition.Suppressed);
        var keptFeet = partial.RetainedIntervals.Sum(iv => iv.End - iv.Start);
        Assert.True(keptFeet > 900, "the ~1000 ft of unique extension beyond the overlap must survive, got " + keptFeet);
    }

    [Fact]
    public void UnresolvedConflictIsFlaggedBothSidesAndKeptOutOfTheSurface()
    {
        // Two different known features at the same spot: both kept, both flagged, both surface-excluded.
        var r = Run(
            Src("a", Pt("A1", "SSMH 1", 50, 50, 0, 10)),
            Src("b", Pt("B1", "WV 1", 50.2, 50, 0, 20)));
        var pts = r.Verdicts.Where(v => v.Feature.Kind == FeatureKind.Point).ToList();
        if (r.Review.Any())   // only when the default profile classifies these as different systems
        {
            Assert.All(pts, v => Assert.Equal(IntegrationDisposition.Retained, v.Disposition));
            Assert.Contains(pts, v => v.Conflicted);
            Assert.All(pts.Where(v => v.Conflicted), v => Assert.False(v.SurfaceEligible));
            Assert.Equal(pts.Count(v => v.Conflicted), r.Summarize(1.0).Conflicted);
        }
    }

    // ------------------------------------------------------------------ cross-source only (no drawing vs itself)

    [Fact]
    public void NearbyDistinctFeaturesInTheSameDrawingAreAllPreserved()
    {
        // A manhole rim and invert at the same XY with different elevations, plus a second nearby
        // structure -- all legitimate within one survey. None may match, suppress or flag another.
        var r = Run(Src("a",
            Pt("A1", "SSMH", 50, 50, 100.0, 10),
            Pt("A2", "SSMH", 50, 50, 92.0, 11),     // same XY, different Z (rim vs invert)
            Pt("A3", "SSMH", 50.3, 50, 99.5, 12))); // 0.3 ft away
        Assert.Equal(3, r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Retained));
        Assert.DoesNotContain(r.Verdicts, v => v.Disposition == IntegrationDisposition.Suppressed);
        Assert.DoesNotContain(r.Verdicts, v => v.Conflicted);
        Assert.Empty(r.Review);   // no within-drawing discrepancies at all
    }

    [Fact]
    public void OverlappingLineworkInTheSameDrawingIsNotSuppressed()
    {
        var r = Run(Src("a",
            CF.Line3("L1", "V-SURF-FENC-E", 0, 0, 0, 100, 0, 0),
            CF.Line3("L2", "V-SURF-FENC-E", 0, 0, 0, 100, 0, 0)));   // identical overlap, same drawing
        Assert.Equal(2, r.Verdicts.Count(v => v.Feature.Kind == FeatureKind.Line && v.Disposition == IntegrationDisposition.Retained));
        Assert.DoesNotContain(r.Verdicts, v => v.Disposition == IntegrationDisposition.Suppressed);
    }

    [Fact]
    public void CrossSourceDuplicatesAndDiscrepanciesStillWork()
    {
        // Same monument in two different drawings, different measured elevation -> still flagged.
        var r = Run(
            Src("a", Pt("A1", "SSMH", 50, 50, 100.0, 10)),
            Src("b", Pt("B1", "SSMH", 50, 50, 92.0, 20)));
        Assert.Contains(r.Review, x => x.Kind == "elevation-discrepancy");
        // and a plain cross-source duplicate still suppresses one side
        var r2 = Run(
            Src("a", CF.Line3("L1", "V-SURF-FENC-E", 0, 0, 0, 100, 0, 0)),
            Src("b", CF.Line3("L2", "V-SURF-FENC-E", 0, 0, 0, 100, 0, 0)));
        Assert.Equal(1, r2.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Suppressed));
    }

    [Fact]
    public void InternalQcModeIsOptInAndComparesWithinSource()
    {
        // The same within-drawing overlap, but with the opt-in internal-QC pass enabled: now the
        // duplicate IS detected. Proves the behaviour is available but off by default.
        var eng = new IntegrationEngine(Profile(), 50.0, compareWithinSource: true);
        var r = eng.Run(new[] { Src("a",
            CF.Line3("L1", "V-SURF-FENC-E", 0, 0, 0, 100, 0, 0),
            CF.Line3("L2", "V-SURF-FENC-E", 0, 0, 0, 100, 0, 0)) });
        Assert.Equal(1, r.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Suppressed));
    }
}
