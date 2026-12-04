using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using FieldCodes.Compare;
using FieldCodes.Cad.Compare;
using FieldCodes.Integrate;

using CivApp = Autodesk.Civil.ApplicationServices;
using CivDb = Autodesk.Civil.DatabaseServices;

namespace FieldCodes.Cad.Integrate
{
    /// <summary>
    /// FTFINTEGRATEBUILD / FTFINTEGRATEQC: write the consolidated authoritative drawing from the
    /// analysis result, and check it. Both are thin wrappers over IntegrationBuildService, which the
    /// FTFINTEGRATE orchestrator also calls.
    ///
    /// BUILD fills the ACTIVE drawing -- opened fresh from the office Civil 3D template, so it
    /// inherits the real point styles, description keys and coordinate zone. UNTESTED in Civil 3D:
    /// native-object creation and point-group creation are validated on the install gate; the
    /// headless layers beneath have unit tests.
    /// </summary>
    public sealed class IntegrateBuildCommands
    {
        [CommandMethod("FTFINTEGRATEBUILD", CommandFlags.Modal)]
        public void Build()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var ed = doc.Editor;
            IntegrationResult result; string outputFolder, stem;
            if (!LoadResult(ed, out result, out outputFolder, out stem)) return;
            IntegrationBuildService.Build(doc, result, outputFolder, stem, true, ed);
        }

        [CommandMethod("FTFINTEGRATEQC", CommandFlags.Modal)]
        public void Qc()
        {
            var doc = Application.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var ed = doc.Editor;
            IntegrationResult result; string outputFolder, stem;
            if (!LoadResult(ed, out result, out outputFolder, out stem)) return;
            IntegrationBuildService.Qc(doc, result, ed);
        }

        private static bool LoadResult(Editor ed, out IntegrationResult result, out string outputFolder, out string stem)
        {
            result = null; outputFolder = string.Empty; stem = string.Empty;
            IntegrationManifest manifest; string manifestDir, manifestPath;
            if (!IntegrateCommands.ResolveManifest(ed, true, out manifest, out manifestDir, out manifestPath)) return false;
            outputFolder = manifest.ResolvedOutputFolder(manifestDir);
            stem = IntegrateCommands.StemFor(manifestPath);
            try { result = IntegrationResultStore.Load(outputFolder, stem); }
            catch (FileNotFoundException) { ed.WriteMessage("\nNo analysis result yet. Run FTFINTEGRATEANALYZE first."); return false; }
            catch (ConfigException ex) { ed.WriteMessage("\n{0}", ex.Message); return false; }
            return true;
        }
    }

    /// <summary>Builds the consolidated native drawing and QCs it. Shared by the BUILD/QC commands and
    /// the FTFINTEGRATE orchestrator.</summary>
    internal static class IntegrationBuildService
    {
        private const string AppId = "FTF_INTEGRATE";
        private const string ReviewLayer = "FTF-REVIEW-CONFLICT";
        private const string SurfaceGroup = "FTF Surface Points";
        private const string ReviewGroup = "FTF Review Points";
        private const string BuiltMarker = "INTEGRATE_BUILT";

        /// <summary>Populates the active drawing. Refuses (item 7) or asks for explicit approval before
        /// writing into a drawing that already has content or was already built into (item 8). Returns
        /// true when the drawing was populated.</summary>
        public static bool Build(Document doc, IntegrationResult result, string outputFolder, string stem, bool interactive, Editor ed)
        {
            var db = doc.Database;

            int existingPoints = 0, existingEntities = 0; bool priorBuilt = false, isCivil = false;
            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartOpenCloseTransaction())
            {
                var cdoc = CivApp.CivilDocument.GetCivilDocument(db);
                isCivil = cdoc != null;
                if (cdoc != null) foreach (ObjectId _ in cdoc.CogoPoints) existingPoints++;
                existingEntities = CountModelSpace(db, tr);
                priorBuilt = !string.IsNullOrEmpty(DrawingStore.ReadCompareText(db, tr, BuiltMarker));
                tr.Commit();
            }

            if (!isCivil)
            {
                ed.WriteMessage("\nThis is not a Civil 3D drawing. Start a new drawing from your survey template, then build.");
                return false;
            }

            // Item 7 + 8: never populate a drawing that already holds information (or was already built
            // into) without an explicit, logged warning and approval.
            if (existingPoints > 0 || existingEntities > 0 || priorBuilt)
            {
                ed.WriteMessage("\nWARNING: this drawing is not empty -- {0} COGO point(s), {1} model-space object(s){2}.",
                    existingPoints, existingEntities, priorBuilt ? ", and it was already built by FTFINTEGRATE" : string.Empty);
                ed.WriteMessage("\nBuilding again can duplicate information. Build into a blank drawing made from the office template.");
                if (!interactive)
                {
                    ed.WriteMessage("\nNot building into a non-empty drawing without confirmation. Cancelled.");
                    return false;
                }
                var kw = new PromptKeywordOptions("\nProceed anyway? [Proceed/Cancel] <Cancel>: ", "Proceed Cancel") { AllowNone = true };
                kw.Keywords.Default = "Cancel";
                var ans = ed.GetKeywords(kw);
                if (ans.Status != PromptStatus.OK || ans.StringResult != "Proceed")
                {
                    ed.WriteMessage("\nCancelled. Nothing was written.");
                    return false;
                }
            }

            BuildOutcome outcome = null;
            FtfSession.Run("FTFINTEGRATEBUILD", (db2, tr2, ed2) => { outcome = BuildInto(db2, tr2, result, stem, ed2); });
            if (FtfSession.LastRunError != null || outcome == null) return false;

            try
            {
                Directory.CreateDirectory(outputFolder);
                var enc = new UTF8Encoding(true);
                File.WriteAllText(Path.Combine(outputFolder, stem + ".built.txt"), outcome.Report.Text(), enc);
                File.WriteAllText(Path.Combine(outputFolder, stem + ".accountability.csv"), Accountability(result, outcome), enc);
            }
            catch (IOException ex) { ed.WriteMessage("\n(could not write the build report: {0})", ex.Message); }

            ed.WriteMessage("\n{0}", outcome.Report.Text());
            ed.WriteMessage("\nPoint groups: \"{0}\" (surface) and \"{1}\" (unresolved -- excluded from the surface). Build the surface from \"{0}\" only.", SurfaceGroup, ReviewGroup);
            ed.WriteMessage("\nFull source-to-integrated accountability: {0}. SAVE AS the consolidated drawing when satisfied.", stem + ".accountability.csv");
            return true;
        }

        private static BuildOutcome BuildInto(Database db, Transaction tr, IntegrationResult result, string stem, Editor ed)
        {
            var cdoc = CivApp.CivilDocument.GetCivilDocument(db);
            var outcome = new BuildOutcome();
            EnsureRegApp(db, tr);
            EnsureReviewLayer(db, tr);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);

            var numbering = new Numbering();
            foreach (ObjectId id in cdoc.CogoPoints)
            {
                var ex = tr.GetObject(id, OpenMode.ForRead) as CivDb.CogoPoint;
                if (ex != null) numbering.Seed(ex.PointNumber);
            }

            foreach (var v in result.Verdicts)
            {
                if (v.Feature == null) continue;
                var review = v.Disposition == IntegrationDisposition.Review || v.Conflicted;
                if (v.Disposition == IntegrationDisposition.Suppressed) continue;   // duplicates are not drawn

                try
                {
                    var f = v.Feature;
                    if (f.Kind == FeatureKind.Point)
                    {
                        if (!string.IsNullOrEmpty(f.BlockName)) BuildBlockOrPoint(db, tr, cdoc, bt, v, review, numbering, outcome);
                        else BuildPoint(db, tr, cdoc, v, review, numbering, outcome);
                    }
                    else if (f.Kind == FeatureKind.Line) BuildLines(db, tr, v, review, outcome);
                    else outcome.Report.Skip(f, "no native survey form (" + f.Kind + ")");
                }
                catch (Autodesk.AutoCAD.Runtime.Exception ex) { outcome.Report.Skip(v.Feature, "AutoCAD: " + ex.Message); }
                catch (System.Exception ex) { outcome.Report.Skip(v.Feature, ex.Message); }
            }

            // Item 5 + 6: an actual point group for approved surface points, and a separate group for
            // the unresolved ones so they are isolated and never pulled into the surface.
            CreatePointGroup(cdoc, tr, SurfaceGroup, outcome.SurfaceNumbers, "FTFINTEGRATE: approved surface points");
            CreatePointGroup(cdoc, tr, ReviewGroup, outcome.ReviewNumbers, "FTFINTEGRATE: unresolved -- verify, keep out of the surface");

            // Item 8: mark the drawing so a second build warns.
            DrawingStore.WriteCompareText(db, tr, BuiltMarker, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) + " " + stem);
            return outcome;
        }

        private static void BuildPoint(Database db, Transaction tr, CivApp.CivilDocument cdoc, FeatureVerdict v, bool review, Numbering numbering, BuildOutcome outcome)
        {
            var f = v.Feature;
            var z = f.Elevation ?? (f.Position.HasZ ? f.Position.Z : 0.0);
            var loc = new Point3d(f.Position.X, f.Position.Y, z);
            // Create the point (we set the number ourselves, below), then let the template's description
            // keys assign the point and label styles and the full description from the raw description.
            var id = cdoc.CogoPoints.Add(loc, f.Description ?? string.Empty, false);
            var cp = (CivDb.CogoPoint)tr.GetObject(id, OpenMode.ForWrite);
            cp.ApplyDescriptionKeys();                                // item 2 (a method in the Civil 3D API)
            var layer = review ? ReviewLayer : f.Layer;              // item 1 / item 6
            if (!string.IsNullOrEmpty(layer)) { try { cp.Layer = layer; } catch { /* layer absent in template */ } }

            // Item 10: keep the original number when it is free; otherwise take the next free number and
            // record the remap -- measured data is never overwritten or moved to satisfy a number.
            long desired;
            var want = TryNumber(f, out desired) && desired > 0 && desired <= uint.MaxValue ? desired : 0;
            var integrated = numbering.Take(want);
            if (want > 0 && integrated != want) outcome.Report.Remapped(f, want, integrated);
            try { cp.PointNumber = (uint)integrated; } catch (System.Exception) { /* keep the number Add assigned */ }
            outcome.Built[v.Key] = integrated;

            StampXData(db, tr, cp, v, integrated);
            if (review) { outcome.ReviewNumbers.Add(integrated); outcome.Report.ReviewPoint(); }
            else { outcome.Report.Point(); if (v.SurfaceEligible) outcome.SurfaceNumbers.Add(integrated); }
        }

        private static void BuildBlockOrPoint(Database db, Transaction tr, CivApp.CivilDocument cdoc, BlockTable bt, FeatureVerdict v, bool review, Numbering numbering, BuildOutcome outcome)
        {
            var f = v.Feature;
            if (!bt.Has(f.BlockName))
            {
                BuildPoint(db, tr, cdoc, v, review, numbering, outcome);
                outcome.Report.Note(f, "block '" + f.BlockName + "' not in template; kept as a COGO point");
                return;
            }
            // Item 9: a template block of the SAME NAME but a different definition would silently draw
            // the wrong symbol. Compare the source signature captured at extract; on a mismatch, do not
            // insert -- place a review COGO point and flag it for a person to verify.
            string srcSig;
            if (f.Attributes != null && f.Attributes.TryGetValue("BlockSig", out srcSig))
            {
                var tmplSig = IntegrateCommands.BlockSignatureOf((BlockTableRecord)tr.GetObject(bt[f.BlockName], OpenMode.ForRead));
                if (srcSig != tmplSig)
                {
                    BuildPoint(db, tr, cdoc, v, true, numbering, outcome);   // force onto the review layer/group
                    outcome.Report.Note(f, "block '" + f.BlockName + "' template definition differs from source (" + srcSig + " vs " + tmplSig + "); inserted as a REVIEW point, verify the symbol");
                    return;
                }
            }
            var br = new BlockReference(new Point3d(f.Position.X, f.Position.Y, f.Position.HasZ ? f.Position.Z : 0.0), bt[f.BlockName]);
            if (!string.IsNullOrEmpty(review ? ReviewLayer : f.Layer)) br.Layer = review ? ReviewLayer : f.Layer;
            CadUtil.AddToModelSpace(db, tr, br);
            StampXData(db, tr, br, v, 0);
            outcome.Report.Block();
        }

        private static void BuildLines(Database db, Transaction tr, FeatureVerdict v, bool review, BuildOutcome outcome)
        {
            var polys = IntegrationGeometry.RetainedPolylines(v.Feature, v.RetainedIntervals);
            var made = 0;
            foreach (var poly in polys)
            {
                if (poly.Count < 2) continue;
                var pts = new Point3dCollection();
                foreach (var p in poly) pts.Add(new Point3d(p.X, p.Y, p.HasZ ? p.Z : 0.0));
                var pl = new Polyline3d(Poly3dType.SimplePoly, pts, false);
                var layer = review ? ReviewLayer : v.Feature.Layer;       // item 1 / item 6
                if (!string.IsNullOrEmpty(layer)) pl.Layer = layer;
                CadUtil.AddToModelSpace(db, tr, pl);
                StampXData(db, tr, pl, v, 0);
                made++;
            }
            outcome.Report.Line(v, made);
        }

        private static void CreatePointGroup(CivApp.CivilDocument cdoc, Transaction tr, string name, List<long> numbers, string description)
        {
            if (numbers.Count == 0) return;
            var id = cdoc.PointGroups.Contains(name) ? cdoc.PointGroups[name] : cdoc.PointGroups.Add(name);
            var pg = (CivDb.PointGroup)tr.GetObject(id, OpenMode.ForWrite);
            pg.Description = description;
            var q = new CivDb.StandardPointGroupQuery
            {
                IncludeNumbers = string.Join(",", numbers.Distinct().OrderBy(n => n).Select(n => n.ToString(CultureInfo.InvariantCulture)).ToArray())
            };
            pg.SetQuery(q);
        }

        // --------------------------------------------------------------- QC

        public static void Qc(Document doc, IntegrationResult result, Editor ed)
        {
            var db = doc.Database;
            FtfSession.Run("FTFINTEGRATEQC", (db2, tr, e) =>
            {
                var cdoc = CivApp.CivilDocument.GetCivilDocument(db2);
                if (cdoc == null) { e.WriteMessage("\nThis is not a Civil 3D drawing."); return; }

                var numbers = new List<long>();
                foreach (ObjectId id in cdoc.CogoPoints)
                {
                    var cp = tr.GetObject(id, OpenMode.ForRead) as CivDb.CogoPoint;
                    if (cp != null) numbers.Add(cp.PointNumber);
                }

                var retainedPoints = result.Verdicts.Count(x => x.Disposition == IntegrationDisposition.Retained && x.Feature != null && x.Feature.Kind == FeatureKind.Point);
                var reviewPoints = result.Verdicts.Count(x => x.Feature != null && x.Feature.Kind == FeatureKind.Point && (x.Conflicted || x.Disposition == IntegrationDisposition.Review));
                var distinct = new HashSet<long>(numbers).Count;
                var summary = result.Summarize(1.0);

                var lines = new List<string> { "FTFINTEGRATEQC:" };
                Check(lines, "accounting balances (every source feature retained/suppressed/review)", summary.Balances);
                Check(lines, string.Format(CultureInfo.InvariantCulture, "point count: {0} in drawing vs {1} expected (retained incl. review)", numbers.Count, retainedPoints), numbers.Count == retainedPoints);
                Check(lines, string.Format(CultureInfo.InvariantCulture, "point numbers unique ({0} points, {1} distinct)", numbers.Count, distinct), numbers.Count == distinct);
                Check(lines, string.Format(CultureInfo.InvariantCulture, "surface point group \"{0}\" present", SurfaceGroup), outcomeGroupPresent(cdoc, SurfaceGroup) || summary.Conflicted == numbers.Count);
                Check(lines, string.Format(CultureInfo.InvariantCulture, "unresolved point group \"{0}\" present when there are conflicts ({1})", ReviewGroup, reviewPoints), reviewPoints == 0 || outcomeGroupPresent(cdoc, ReviewGroup));
                if (summary.Conflicted > 0) lines.Add("    note: " + summary.Conflicted + " conflicted point(s) are on layer " + ReviewLayer + " and in \"" + ReviewGroup + "\" -- excluded from the surface until resolved.");

                var pass = summary.Balances && numbers.Count == retainedPoints && numbers.Count == distinct;
                lines.Add(pass ? "RESULT: PASS" : "RESULT: NEEDS ATTENTION");
                e.WriteMessage("\n{0}", string.Join("\n", lines));
            });
        }

        private static bool outcomeGroupPresent(CivApp.CivilDocument cdoc, string name)
        {
            try { return cdoc.PointGroups.Contains(name); } catch (System.Exception) { return false; }
        }

        // --------------------------------------------------------------- helpers

        private static int CountModelSpace(Database db, Transaction tr)
        {
            var n = 0;
            var ms = CadUtil.ModelSpace(db, tr, OpenMode.ForRead);
            foreach (ObjectId _ in ms) n++;
            return n;
        }

        private static void EnsureRegApp(Database db, Transaction tr)
        {
            var rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (rat.Has(AppId)) return;
            rat.UpgradeOpen();
            var r = new RegAppTableRecord { Name = AppId };
            rat.Add(r);
            tr.AddNewlyCreatedDBObject(r, true);
        }

        private static void EnsureReviewLayer(Database db, Transaction tr)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(ReviewLayer)) return;
            lt.UpgradeOpen();
            var rec = new LayerTableRecord { Name = ReviewLayer, Color = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByAci, 1) };
            lt.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }

        /// <summary>Item 10: stamps source-to-integrated accountability on the created entity --
        /// source drawing id, original handle, original and integrated point number.</summary>
        private static void StampXData(Database db, Transaction tr, Entity entity, FeatureVerdict v, long integrated)
        {
            long orig;
            var origStr = TryNumber(v.Feature, out orig) ? orig.ToString(CultureInfo.InvariantCulture) : string.Empty;
            using (var rb = new ResultBuffer(
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, AppId),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, v.SourceId ?? string.Empty),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, v.Feature != null ? v.Feature.Handle : string.Empty),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, "orig#:" + origStr),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, "int#:" + (integrated > 0 ? integrated.ToString(CultureInfo.InvariantCulture) : string.Empty)),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, "disp:" + v.Disposition + (v.Conflicted ? "/conflict" : string.Empty))))
            {
                entity.XData = rb;
            }
        }

        private static string Accountability(IntegrationResult result, BuildOutcome outcome)
        {
            var sb = new StringBuilder();
            sb.AppendLine("IntegratedNumber,SourceId,OriginalHandle,OriginalNumber,Disposition,Conflicted,SurfaceEligible,Kind,Layer,Description");
            foreach (var v in result.Verdicts)
            {
                if (v.Feature == null) continue;
                long integrated;
                var intStr = outcome.Built.TryGetValue(v.Key, out integrated) ? integrated.ToString(CultureInfo.InvariantCulture)
                    : (!string.IsNullOrEmpty(v.RepresentativeKey) && outcome.Built.TryGetValue(v.RepresentativeKey, out integrated) ? integrated.ToString(CultureInfo.InvariantCulture) : string.Empty);
                long orig;
                var origStr = TryNumber(v.Feature, out orig) ? orig.ToString(CultureInfo.InvariantCulture) : string.Empty;
                sb.AppendLine(string.Join(",", new[]
                {
                    intStr, Csv(v.SourceId), Csv(v.Feature.Handle), origStr, v.Disposition.ToString(),
                    v.Conflicted ? "yes" : "no", v.SurfaceEligible ? "yes" : "no",
                    v.Feature.Kind.ToString(), Csv(v.Feature.Layer), Csv(v.Feature.Description)
                }));
            }
            return sb.ToString();
        }

        private static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }

        private static bool TryNumber(CompareFeature f, out long number)
        {
            number = 0;
            string s;
            if (f == null || f.Attributes == null || !f.Attributes.TryGetValue("PointNumber", out s)) return false;
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        }

        private static void Check(List<string> lines, string label, bool ok)
        {
            lines.Add("  [" + (ok ? "ok " : "!! ") + "] " + label);
        }
    }

    /// <summary>Hands out point numbers without collision: the original number when it is still free,
    /// otherwise the next free number. Never reassigns a number already given out or already in the
    /// drawing.</summary>
    internal sealed class Numbering
    {
        private readonly HashSet<long> _used = new HashSet<long>();
        private long _cursor = 1;

        public void Seed(long n) { if (n > 0) _used.Add(n); }

        public long Take(long desired)
        {
            if (desired > 0 && _used.Add(desired)) return desired;
            while (!_used.Add(_cursor)) _cursor++;
            return _cursor;
        }
    }

    internal sealed class BuildOutcome
    {
        public BuildReport Report = new BuildReport();
        public readonly Dictionary<string, long> Built = new Dictionary<string, long>();
        public readonly List<long> SurfaceNumbers = new List<long>();
        public readonly List<long> ReviewNumbers = new List<long>();
    }

    internal sealed class BuildReport
    {
        private int _points, _reviewPoints, _lines, _lineSpans, _blocks;
        private readonly List<string> _skipped = new List<string>();
        private readonly List<string> _remapped = new List<string>();
        private readonly List<string> _notes = new List<string>();

        public void Point() { _points++; }
        public void ReviewPoint() { _reviewPoints++; }
        public void Line(FeatureVerdict v, int spans) { if (spans > 0) { _lines++; _lineSpans += spans; } }
        public void Block() { _blocks++; }
        public void Skip(CompareFeature f, string why) { _skipped.Add((f != null ? f.Handle : "?") + ": " + why); }
        public void Note(CompareFeature f, string why) { _notes.Add((f != null ? f.Handle : "?") + ": " + why); }
        public void Remapped(CompareFeature f, long wanted, long got) { _remapped.Add((f != null ? f.Handle : "?") + ": number " + wanted + " was taken, kept " + got); }

        public string Text()
        {
            var lines = new List<string>
            {
                "FTFINTEGRATEBUILD: consolidated drawing populated",
                string.Format(CultureInfo.InvariantCulture, "  production COGO points: {0}", _points),
                string.Format(CultureInfo.InvariantCulture, "  review/conflict COGO points: {0} (on " + "FTF-REVIEW-CONFLICT" + ", excluded from the surface)", _reviewPoints),
                string.Format(CultureInfo.InvariantCulture, "  retained lines: {0} ({1} polyline span(s) incl. partial-line extensions)", _lines, _lineSpans),
                string.Format(CultureInfo.InvariantCulture, "  blocks: {0}", _blocks)
            };
            if (_remapped.Count > 0)
            {
                lines.Add("  point-number collisions kept rather than overwritten:");
                foreach (var r in _remapped) lines.Add("    - " + r);
            }
            if (_notes.Count > 0)
            {
                lines.Add("  built with a note:");
                foreach (var n in _notes) lines.Add("    - " + n);
            }
            if (_skipped.Count > 0)
            {
                lines.Add("  not built (no native survey form; re-derive from the retained set if needed):");
                foreach (var s in _skipped) lines.Add("    - " + s);
            }
            lines.Add("");
            lines.Add("Native-geometry note: retained linework is rebuilt as 3D polylines carrying the measured");
            lines.Add("vertices and elevations. Converting from survey figures / feature lines / arcs to 3D");
            lines.Add("polylines loses figure-database and feature-line intelligence and renders true arcs as their");
            lines.Add("extracted vertices (curves were densified at extraction for comparison). Measured vertices");
            lines.Add("are never moved; partial-overlap splits add only the split-point, no other interpolation.");
            lines.Add("Linetype/color/lineweight come ByLayer from each entity's production layer.");
            return string.Join("\n", lines);
        }
    }
}
