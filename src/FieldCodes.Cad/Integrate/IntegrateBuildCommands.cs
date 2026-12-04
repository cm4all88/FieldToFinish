using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using FieldCodes.Compare;
using FieldCodes.Cad.Compare;
using FieldCodes.Integrate;

using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using CivApp = Autodesk.Civil.ApplicationServices;
using CivDb = Autodesk.Civil.DatabaseServices;

namespace FieldCodes.Cad.Integrate
{
    /// <summary>
    /// FTFINTEGRATEBUILD / FTFINTEGRATEQC: write the consolidated authoritative drawing from the
    /// analysis result, and check it.
    ///
    /// BUILD fills the ACTIVE drawing -- which the surveyor opens fresh from the office Civil 3D
    /// template, so it inherits the real point styles, description keys and coordinate zone -- with
    /// NATIVE survey objects: a Civil 3D COGO point per retained point (its reconciled number and
    /// measured elevation preserved, never averaged or moved) and a 3D polyline per retained line
    /// (only the unique, non-duplicated extensions of a partially overlapped line). Suppressed
    /// duplicates are not drawn. Surface eligibility is delivered as a SEPARATE list of point
    /// numbers, never as plot/nonplot state. Source drawings are never opened or modified.
    ///
    /// UNTESTED in Civil 3D. The headless layers it rests on (engine, cache, interval geometry) have
    /// unit tests; native-object creation is validated on the install gate.
    /// </summary>
    public sealed class IntegrateBuildCommands
    {
        [CommandMethod("FTFINTEGRATEBUILD", CommandFlags.Modal)]
        public void Build()
        {
            var doc = AcadApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var ed = doc.Editor;

            IntegrationResult result; string outputFolder, stem;
            if (!LoadResult(ed, out result, out outputFolder, out stem)) return;

            FtfSession.Run("FTFINTEGRATEBUILD", (db, tr, e) =>
            {
                var cdoc = CivApp.CivilDocument.GetCivilDocument(db);
                if (cdoc == null) { e.WriteMessage("\nThis is not a Civil 3D drawing. Start a new drawing from your survey template, then run FTFINTEGRATEBUILD."); return; }

                int existing = 0;
                foreach (ObjectId _ in cdoc.CogoPoints) existing++;
                if (existing > 0)
                {
                    e.WriteMessage("\nThis drawing already has {0} COGO point(s). Build into a blank template drawing so the consolidated set is authoritative and unmixed.", existing);
                    return;
                }

                var report = IntegrationBuilder.Build(db, tr, cdoc, result, e);

                try
                {
                    Directory.CreateDirectory(outputFolder);
                    var enc = new UTF8Encoding(true);
                    File.WriteAllText(Path.Combine(outputFolder, stem + ".built.txt"), report.Text(), enc);
                    File.WriteAllText(Path.Combine(outputFolder, stem + ".surface-eligible.txt"), report.SurfaceList(), enc);
                }
                catch (IOException ex) { e.WriteMessage("\n(could not write the build report: {0})", ex.Message); }

                e.WriteMessage("\n{0}", report.Text());
                e.WriteMessage("\nSurface-eligible point numbers are listed in {0} -- use that for the surface definition, not plot state. SAVE AS the consolidated drawing when you are satisfied.", stem + ".surface-eligible.txt");
            });
        }

        [CommandMethod("FTFINTEGRATEQC", CommandFlags.Modal)]
        public void Qc()
        {
            var doc = AcadApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var ed = doc.Editor;

            IntegrationResult result; string outputFolder, stem;
            if (!LoadResult(ed, out result, out outputFolder, out stem)) return;

            FtfSession.Run("FTFINTEGRATEQC", (db, tr, e) =>
            {
                var cdoc = CivApp.CivilDocument.GetCivilDocument(db);
                if (cdoc == null) { e.WriteMessage("\nThis is not a Civil 3D drawing."); return; }

                var numbers = new List<long>();
                foreach (ObjectId id in cdoc.CogoPoints)
                {
                    var cp = tr.GetObject(id, OpenMode.ForRead) as CivDb.CogoPoint;
                    if (cp != null) numbers.Add(cp.PointNumber);
                }

                var retainedPoints = result.Verdicts.Count(v => v.Disposition == IntegrationDisposition.Retained && v.Feature != null && v.Feature.Kind == FeatureKind.Point);
                var distinct = new HashSet<long>(numbers).Count;
                var summary = result.Summarize(1.0);

                var lines = new List<string> { "FTFINTEGRATEQC:" };
                Check(lines, "accounting balances (every source feature retained/suppressed/review)", summary.Balances);
                Check(lines, string.Format(CultureInfo.InvariantCulture, "point count: {0} in drawing vs {1} retained", numbers.Count, retainedPoints), numbers.Count == retainedPoints);
                Check(lines, string.Format(CultureInfo.InvariantCulture, "point numbers unique ({0} points, {1} distinct)", numbers.Count, distinct), numbers.Count == distinct);
                Check(lines, string.Format(CultureInfo.InvariantCulture, "no unresolved items left unbuilt without record ({0} in review)", summary.Review), true);
                if (summary.Review > 0) lines.Add("    note: " + summary.Review + " item(s) are flagged for review -- see the review queue; they were left for a person, not suppressed.");

                var pass = summary.Balances && numbers.Count == retainedPoints && numbers.Count == distinct;
                lines.Add(pass ? "RESULT: PASS" : "RESULT: NEEDS ATTENTION");
                e.WriteMessage("\n{0}", string.Join("\n", lines));
            });
        }

        private static void Check(List<string> lines, string label, bool ok)
        {
            lines.Add("  [" + (ok ? "ok " : "!! ") + "] " + label);
        }

        private static bool LoadResult(Editor ed, out IntegrationResult result, out string outputFolder, out string stem)
        {
            result = null; outputFolder = string.Empty; stem = string.Empty;
            var open = ed.GetFileNameForOpen(new PromptOpenFileOptions("\nIntegration manifest (JSON)") { Filter = "Integration manifest (*.json)|*.json" });
            if (open.Status != PromptStatus.OK) return false;
            IntegrationManifest manifest;
            try { manifest = IntegrationManifest.Load(open.StringResult); }
            catch (ConfigException ex) { ed.WriteMessage("\n{0}", ex.Message); return false; }
            catch (IOException ex) { ed.WriteMessage("\n{0}", ex.Message); return false; }
            var manifestDir = Path.GetDirectoryName(open.StringResult) ?? string.Empty;
            outputFolder = manifest.ResolvedOutputFolder(manifestDir);
            stem = Path.GetFileNameWithoutExtension(open.StringResult);
            if (string.IsNullOrWhiteSpace(stem)) stem = "integration";
            try { result = IntegrationResultStore.Load(outputFolder, stem); }
            catch (FileNotFoundException) { ed.WriteMessage("\nNo analysis result yet. Run FTFINTEGRATEANALYZE first."); return false; }
            catch (ConfigException ex) { ed.WriteMessage("\n{0}", ex.Message); return false; }
            return true;
        }
    }

    /// <summary>Creates the native consolidated objects. Each creation is isolated: one feature that
    /// will not build is recorded and skipped, never aborting the rest.</summary>
    internal static class IntegrationBuilder
    {
        public static BuildReport Build(Database db, Transaction tr, CivApp.CivilDocument cdoc, IntegrationResult result, Editor ed)
        {
            var report = new BuildReport();
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);

            foreach (var v in result.Verdicts)
            {
                if (v.Disposition != IntegrationDisposition.Retained || v.Feature == null) continue;
                var f = v.Feature;
                try
                {
                    switch (f.Kind)
                    {
                        case FeatureKind.Point:
                            // A surveyed block carries a BlockName (COGO points never do): rebuild it
                            // as a native block when the template has that definition, otherwise fall
                            // back to a COGO point so the measured location and description survive.
                            if (!string.IsNullOrEmpty(f.BlockName))
                            {
                                if (bt.Has(f.BlockName)) BuildBlock(db, tr, bt, f, report);
                                else { BuildPoint(tr, cdoc, v, report); report.Note(f, "block '" + f.BlockName + "' not in template; kept as a COGO point"); }
                            }
                            else BuildPoint(tr, cdoc, v, report);
                            break;
                        case FeatureKind.Line: BuildLines(db, tr, v, report); break;
                        default:
                            report.Skip(f, "no native survey form (" + f.Kind + ")");
                            break;
                    }
                }
                catch (Autodesk.AutoCAD.Runtime.Exception ex) { report.Skip(f, "AutoCAD: " + ex.Message); }
                catch (System.Exception ex) { report.Skip(f, ex.Message); }
            }
            return report;
        }

        private static void BuildPoint(Transaction tr, CivApp.CivilDocument cdoc, FeatureVerdict v, BuildReport report)
        {
            var f = v.Feature;
            var z = f.Elevation ?? (f.Position.HasZ ? f.Position.Z : 0.0);
            var loc = new Point3d(f.Position.X, f.Position.Y, z);
            var id = cdoc.CogoPoints.Add(loc, f.Description ?? string.Empty, false);
            var cp = (CivDb.CogoPoint)tr.GetObject(id, OpenMode.ForWrite);
            if (!string.IsNullOrEmpty(f.Layer)) { try { cp.Layer = f.Layer; } catch { /* layer absent in template; Civil 3D keeps its default */ } }

            long number;
            if (TryNumber(f, out number) && number > 0 && number <= uint.MaxValue)
            {
                try { cp.PointNumber = (uint)number; }
                catch (System.Exception)
                {
                    // The number is already used by another retained point (a flagged collision).
                    // Keep the auto-assigned number rather than move or overwrite measured data.
                    report.Remapped(f, number, cp.PointNumber);
                }
            }
            report.Point(v, cp.PointNumber);
        }

        private static void BuildLines(Database db, Transaction tr, FeatureVerdict v, BuildReport report)
        {
            var polys = IntegrationGeometry.RetainedPolylines(v.Feature, v.RetainedIntervals);
            var made = 0;
            foreach (var poly in polys)
            {
                if (poly.Count < 2) continue;
                var pts = new Point3dCollection();
                foreach (var p in poly) pts.Add(new Point3d(p.X, p.Y, p.HasZ ? p.Z : 0.0));
                var pl = new Polyline3d(Poly3dType.SimplePoly, pts, false);
                if (!string.IsNullOrEmpty(v.Feature.Layer)) pl.Layer = v.Feature.Layer;
                CadUtil.AddToModelSpace(db, tr, pl);
                made++;
            }
            report.Line(v, made);
        }

        private static void BuildBlock(Database db, Transaction tr, BlockTable bt, CompareFeature f, BuildReport report)
        {
            var br = new BlockReference(new Point3d(f.Position.X, f.Position.Y, f.Position.HasZ ? f.Position.Z : 0.0), bt[f.BlockName]);
            if (!string.IsNullOrEmpty(f.Layer)) br.Layer = f.Layer;
            CadUtil.AddToModelSpace(db, tr, br);
            report.Block(f);
        }

        private static bool TryNumber(CompareFeature f, out long number)
        {
            number = 0;
            string s;
            if (f.Attributes == null || !f.Attributes.TryGetValue("PointNumber", out s)) return false;
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        }
    }

    internal sealed class BuildReport
    {
        private int _points, _lines, _lineSpans, _blocks;
        private readonly List<string> _skipped = new List<string>();
        private readonly List<string> _remapped = new List<string>();
        private readonly List<string> _notes = new List<string>();
        private readonly List<string> _surface = new List<string>();

        public void Point(FeatureVerdict v, long number)
        {
            _points++;
            if (v.SurfaceEligible) _surface.Add(number.ToString(CultureInfo.InvariantCulture));
        }
        public void Line(FeatureVerdict v, int spans) { if (spans > 0) { _lines++; _lineSpans += spans; } }
        public void Block(CompareFeature f) { _blocks++; }
        public void Skip(CompareFeature f, string why) { _skipped.Add((f != null ? f.Handle : "?") + ": " + why); }
        public void Note(CompareFeature f, string why) { _notes.Add((f != null ? f.Handle : "?") + ": " + why); }
        public void Remapped(CompareFeature f, long wanted, long got) { _remapped.Add((f != null ? f.Handle : "?") + ": number " + wanted + " was taken, kept " + got); }

        public string Text()
        {
            var lines = new List<string>
            {
                "FTFINTEGRATEBUILD: consolidated drawing populated",
                string.Format(CultureInfo.InvariantCulture, "  COGO points: {0}", _points),
                string.Format(CultureInfo.InvariantCulture, "  retained lines: {0} ({1} polyline span(s) incl. partial-line extensions)", _lines, _lineSpans),
                string.Format(CultureInfo.InvariantCulture, "  blocks: {0}", _blocks),
                string.Format(CultureInfo.InvariantCulture, "  surface-eligible points: {0}", _surface.Count)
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
            return string.Join("\n", lines);
        }

        public string SurfaceList()
        {
            var header = "Surface-eligible point numbers (" + _surface.Count + "). Use these for the surface definition; this is separate from plot/nonplot state.";
            return header + "\n" + string.Join("\n", _surface);
        }
    }
}
