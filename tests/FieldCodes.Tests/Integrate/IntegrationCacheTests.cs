using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FieldCodes;
using FieldCodes.Compare;
using FieldCodes.Integrate;
using Xunit;

namespace FieldCodes.Tests;

/// <summary>
/// The CAD-free consolidation manifest and per-drawing cache: the resumability and
/// order-independence contract the batch extract/analyze pipeline rests on. No Civil 3D here --
/// extraction and the consolidated build are validated separately on the install gate.
/// </summary>
public sealed class IntegrationCacheTests
{
    private static CompareDataset DatasetWith(params CompareFeature[] fs)
    {
        var d = new CompareDataset { Source = CompareSource.Survey, Name = "x", UnitsPerFoot = 1.0 };
        foreach (var f in fs) d.Add(f);
        return d;
    }

    private static IntegrationCacheEntry Entry(string id, CompareDataset d)
    {
        return new IntegrationCacheEntry
        {
            SourceId = id,
            Name = id,
            DrawingPath = id + ".dwg",
            CoordinateSystem = "WA-S",
            HorizontalUnit = "USFT",
            VerticalUnit = "USFT",
            VerticalDatum = "NAVD88",
            UnitsPerFoot = 1.0,
            FeatureCount = d.Features.Count,
            Dataset = d
        };
    }

    private static string TempDir()
    {
        var p = Path.Combine(Path.GetTempPath(), "ftfx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(p);
        return p;
    }

    // ------------------------------------------------------------------ manifest

    [Fact]
    public void ManifestValidationRejectsDuplicateIdsAndMissingFolders()
    {
        var m = new IntegrationManifest
        {
            Sources =
            {
                new IntegrationSourceSpec { Id = "s1", Drawing = "a.dwg" },
                new IntegrationSourceSpec { Id = "s1", Drawing = "b.dwg" }
            }
        };
        var problems = new List<string>();
        m.Validate(problems);
        Assert.Contains(problems, p => p.Contains("used twice"));
        Assert.Contains(problems, p => p.Contains("cacheFolder"));
        Assert.Contains(problems, p => p.Contains("outputFolder"));
    }

    [Fact]
    public void ManifestIdDefaultsToFileStemAndSurvivesJsonRoundTrip()
    {
        var m = new IntegrationManifest
        {
            CacheFolder = "cache",
            OutputFolder = "out",
            Sources = { new IntegrationSourceSpec { Drawing = @"C:\jobs\PMX_125_Artic_Ice.dwg" } }
        };
        Assert.Equal("PMX_125_Artic_Ice", m.IdFor(m.Sources[0]));
        var back = IntegrationManifest.FromJson(m.ToJson());
        Assert.Single(back.Sources);
        Assert.Equal("PMX_125_Artic_Ice", back.IdFor(back.Sources[0]));
        Assert.Equal("cache", back.CacheFolder);
    }

    // ------------------------------------------------------------------ cache round-trip

    [Fact]
    public void CacheEntryRoundTripsDatasetAndCoordinateMetadata()
    {
        var d = DatasetWith(CF.Cogo("A1", "WV 5", 10, 10, 100, "V-NODE"));
        var e = Entry("s1", d);
        var back = IntegrationCacheEntry.FromJson(e.ToJson());
        Assert.Equal("s1", back.SourceId);
        Assert.Equal("NAVD88", back.VerticalDatum);
        Assert.Equal(1, back.Dataset.Features.Count);
        Assert.Equal("A1", back.Dataset.Features[0].Handle);
        // and it bridges to an engine source cleanly
        var src = back.ToSource();
        Assert.Equal("s1", src.SourceId);
        Assert.Equal(1.0, src.UnitsPerFoot);
        Assert.Single(src.Dataset.Features);
    }

    [Fact]
    public void SaveThenTryLoadReturnsTheEntry()
    {
        var dir = TempDir();
        try
        {
            IntegrationCacheStore.Save(dir, Entry("PMX 128", DatasetWith(CF.Cogo("A1", "WV", 1, 2, 3, "V-NODE"))));
            IntegrationCacheEntry got;
            Assert.True(IntegrationCacheStore.TryLoad(dir, "PMX 128", out got));
            Assert.Equal("PMX 128", got.SourceId);
            Assert.False(IntegrationCacheStore.TryLoad(dir, "not there", out _));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ------------------------------------------------------------------ resumability

    [Fact]
    public void StalenessDetectsAChangedSourceButNotAMatchingOrMissingOne()
    {
        var dir = TempDir();
        try
        {
            var src = Path.Combine(dir, "a.dwg");
            File.WriteAllText(src, "original");
            var info = new FileInfo(src);
            var e = Entry("a", DatasetWith());
            e.SourceLengthBytes = info.Length;
            e.SourceLastWriteUtc = info.LastWriteTimeUtc.ToString("o");

            Assert.False(e.IsStaleFor(new FileInfo(src)));            // unchanged -> fresh

            File.WriteAllText(src, "a much longer body than before");  // size changes
            Assert.True(e.IsStaleFor(new FileInfo(src)));              // changed -> stale

            Assert.False(e.IsStaleFor(new FileInfo(Path.Combine(dir, "gone.dwg")))); // missing -> not stale
        }
        finally { Directory.Delete(dir, true); }
    }

    // ------------------------------------------------------------------ load-all + order independence

    [Fact]
    public void LoadAllReportsMissingSourcesInsteadOfThrowing()
    {
        var dir = TempDir();
        try
        {
            var m = new IntegrationManifest
            {
                CacheFolder = dir, OutputFolder = dir,
                Sources =
                {
                    new IntegrationSourceSpec { Id = "a", Drawing = "a.dwg" },
                    new IntegrationSourceSpec { Id = "b", Drawing = "b.dwg" }
                }
            };
            IntegrationCacheStore.Save(dir, Entry("a", DatasetWith(CF.Cogo("A1", "WV", 1, 1, 0, "V-NODE"))));
            var missing = new List<string>();
            var sources = IntegrationCacheStore.LoadAll(m, dir, missing);
            Assert.Single(sources);
            Assert.Equal("a", sources[0].SourceId);
            Assert.Equal(new[] { "b" }, missing.ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AnalysisOverCacheIsIndependentOfManifestOrder()
    {
        var dir = TempDir();
        try
        {
            IntegrationCacheStore.Save(dir, Entry("a", DatasetWith(CF.Cogo("A1", "WV 5", 10, 10, 0, "V-NODE"))));
            IntegrationCacheStore.Save(dir, Entry("b", DatasetWith(CF.Cogo("B1", "WV 9", 10.2, 10, 0, "V-NODE"))));

            var m1 = new IntegrationManifest { CacheFolder = dir, OutputFolder = dir,
                Sources = { new IntegrationSourceSpec { Id = "a", Drawing = "a.dwg" }, new IntegrationSourceSpec { Id = "b", Drawing = "b.dwg" } } };
            var m2 = new IntegrationManifest { CacheFolder = dir, OutputFolder = dir,
                Sources = { new IntegrationSourceSpec { Id = "b", Drawing = "b.dwg" }, new IntegrationSourceSpec { Id = "a", Drawing = "a.dwg" } } };

            var r1 = new IntegrationEngine(CompareProfile.CreateDefault()).Run(IntegrationCacheStore.LoadAll(m1, dir, null));
            var r2 = new IntegrationEngine(CompareProfile.CreateDefault()).Run(IntegrationCacheStore.LoadAll(m2, dir, null));

            // Same retained point regardless of which manifest order fed the engine.
            string Retained(IntegrationResult r) => r.Verdicts.Single(v => v.Disposition == IntegrationDisposition.Retained).Key;
            Assert.Equal(Retained(r1), Retained(r2));
            Assert.Equal(r1.Verdicts.Count, r2.Verdicts.Count);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SanitizeKeepsDistinctIdsDistinctAndStripsPathCharacters()
    {
        Assert.Equal("PMX_125", IntegrationCacheStore.FileNameFor("PMX/125").Replace(IntegrationCacheStore.Extension, ""));
        Assert.NotEqual(IntegrationCacheStore.FileNameFor("a"), IntegrationCacheStore.FileNameFor("b"));
    }
}
