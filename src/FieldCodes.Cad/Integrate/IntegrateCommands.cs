using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using FieldCodes.Compare;
using FieldCodes.Cad.Compare;
using FieldCodes.Integrate;

using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;
using CivApp = Autodesk.Civil.ApplicationServices;

namespace FieldCodes.Cad.Integrate
{
    /// <summary>
    /// FTFINTEGRATE: consolidate ~100 traditional survey drawings into one authoritative dataset.
    ///
    /// The pipeline is decoupled so Civil 3D only opens one drawing at a time and the N-way
    /// comparison runs headless:
    ///   EXTRACT  -- open each source drawing (one at a time), read its features natively, cache a
    ///               dataset + coordinate context. Source drawings are READ ONLY. Resumable.
    ///   ANALYZE  -- run the headless IntegrationEngine over the cache; write the result + reports.
    ///   REVIEW   -- print the summary, the review queue and the point-number cross-reference.
    ///   BUILD    -- (increment 2c) write a NEW consolidated drawing with native survey objects.
    ///   QC       -- (increment 2c) verify the built drawing against the analysis result.
    ///
    /// UNTESTED in Civil 3D. The headless manifest/cache/engine layers have unit tests; EXTRACT and
    /// the forthcoming BUILD/QC are validated on the install gate against real drawings.
    /// </summary>
    public sealed class IntegrateCommands
    {
        /// <summary>Extracts every source drawing in a manifest into the cache. Skips drawings
        /// already cached and unchanged, so a re-run resumes where an interrupted one stopped.</summary>
        [CommandMethod("FTFINTEGRATEEXTRACT", CommandFlags.Modal)]
        public void Extract()
        {
            var doc = AcadApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var ed = doc.Editor;

            IntegrationManifest manifest; string manifestDir, manifestPath;
            if (!ResolveManifest(ed, true, out manifest, out manifestDir, out manifestPath)) return;

            int failed;
            ExtractAll(manifest, manifestDir, doc.Database, ed, out failed);
            if (failed == 0) ed.WriteMessage("\nReady for FTFINTEGRATEANALYZE.");
        }

        /// <summary>Extracts every source in the manifest into the cache, one drawing open at a time.
        /// Resumable: a fresh cache entry that still matches its source is skipped. Returns the counts;
        /// <paramref name="failed"/> is how many could not be read.</summary>
        private static void ExtractAll(IntegrationManifest manifest, string manifestDir, Database hostDb, Editor ed, out int failed)
        {
            var cacheFolder = manifest.ResolvedCacheFolder(manifestDir);
            Directory.CreateDirectory(cacheFolder);
            var rules = CompareSession.RulesOrNull(hostDb);
            int extracted = 0, skipped = 0; failed = 0;

            foreach (var spec in manifest.Sources)
            {
                var id = manifest.IdFor(spec);
                var name = manifest.NameFor(spec);
                var drawingPath = manifest.ResolvedDrawing(spec, manifestDir);
                ed.WriteMessage("\n=== {0} ===", name);

                if (!File.Exists(drawingPath)) { ed.WriteMessage("\n  drawing not found: {0}", drawingPath); failed++; continue; }

                IntegrationCacheEntry existing;
                if (IntegrationCacheStore.TryLoad(cacheFolder, id, out existing) && !existing.IsStaleFor(new FileInfo(drawingPath)))
                {
                    ed.WriteMessage("\n  cached already ({0} features) -- skipping", existing.FeatureCount);
                    skipped++;
                    continue;
                }

                try
                {
                    var entry = ExtractOne(id, name, drawingPath, manifest.ProfileFor(spec), rules, ed);
                    IntegrationCacheStore.Save(cacheFolder, entry);
                    ed.WriteMessage("\n  extracted {0} features ({1} ft/unit, CS {2})", entry.FeatureCount, entry.UnitsPerFoot, string.IsNullOrEmpty(entry.CoordinateSystem) ? "(unset)" : entry.CoordinateSystem);
                    extracted++;
                }
                catch (Autodesk.AutoCAD.Runtime.Exception ex) { ed.WriteMessage("\n  FAILED (AutoCAD): {0}", ex.Message); failed++; }
                catch (ConfigException ex) { ed.WriteMessage("\n  FAILED: {0}", ex.Message); failed++; }
                catch (IOException ex) { ed.WriteMessage("\n  FAILED: {0}", ex.Message); failed++; }
            }

            ed.WriteMessage("\n\nExtract: {0} extracted, {1} already cached, {2} failed. Cache: {3}", extracted, skipped, failed, cacheFolder);
        }

        /// <summary>Opens one source drawing as a side database (never as a document), reads its
        /// survey features natively, and records the coordinate context. The source is only read.</summary>
        private static IntegrationCacheEntry ExtractOne(string id, string name, string drawingPath, string profileName, RulesConfig rules, Editor ed)
        {
            using (var db = new Database(false, true))
            {
                db.ReadDwgFile(drawingPath, FileShare.Read, true, string.Empty);
                db.CloseInput(true);
                var previous = HostApplicationServices.WorkingDatabase;
                HostApplicationServices.WorkingDatabase = db;
                try
                {
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        var resolution = CompareProfile.Resolve(profileName, Path.GetDirectoryName(drawingPath), CompareSession.PluginDirectory(), rules);
                        var profile = resolution.Profile;
                        if (rules != null && resolution.Level != "BuiltIn") profile.ApplySurveyDefaultsFrom(rules);

                        CompareDataset dataset;
                        using (var progress = new EditorProgress(ed))
                        {
                            progress.Stage("Reading " + Path.GetFileName(drawingPath));
                            dataset = CompareDrawingReader.ReadSurvey(db, tr, profile, null, progress);
                        }
                        StampBlockSignatures(db, tr, dataset);
                        tr.Commit();

                        var info = new FileInfo(drawingPath);
                        return new IntegrationCacheEntry
                        {
                            SourceId = id,
                            Name = name,
                            DrawingPath = drawingPath,
                            Profile = profile.Name,
                            CoordinateSystem = ReadCoordinateSystem(db),
                            HorizontalUnit = UnitLabel(db),
                            VerticalUnit = UnitLabel(db),
                            VerticalDatum = string.Empty,
                            UnitsPerFoot = dataset.UnitsPerFoot,
                            ExtractedUtc = DateTime.UtcNow.ToString("o"),
                            SourceLengthBytes = info.Length,
                            SourceLastWriteUtc = info.LastWriteTimeUtc.ToString("o"),
                            FeatureCount = dataset.Features.Count,
                            Dataset = dataset
                        };
                    }
                }
                finally { HostApplicationServices.WorkingDatabase = previous; }
            }
        }

        /// <summary>Records each surveyed block's source definition signature on its feature, so BUILD
        /// can tell when the office template holds a DIFFERENT definition under the same block name and
        /// refuse to insert a wrong symbol silently (item 9).</summary>
        private static void StampBlockSignatures(Database db, Transaction tr, CompareDataset dataset)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in dataset.Features)
            {
                if (string.IsNullOrEmpty(f.BlockName)) continue;
                string sig;
                if (!cache.TryGetValue(f.BlockName, out sig))
                {
                    sig = bt.Has(f.BlockName) ? BlockSignatureOf((BlockTableRecord)tr.GetObject(bt[f.BlockName], OpenMode.ForRead)) : string.Empty;
                    cache[f.BlockName] = sig;
                }
                if (sig.Length == 0) continue;
                if (f.Attributes == null) f.Attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                f.Attributes["BlockSig"] = sig;
            }
        }

        /// <summary>A lightweight, drawing-independent signature of a block definition: the count of
        /// entities in it. Equal counts are treated as the same symbol; a different count means a
        /// different definition under the same name.</summary>
        internal static string BlockSignatureOf(BlockTableRecord btr)
        {
            var n = 0;
            foreach (ObjectId _ in btr) n++;
            return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Runs the headless N-way comparison over the cache and writes the result + reports.
        /// No CAD work -- the active drawing is only the command host.</summary>
        [CommandMethod("FTFINTEGRATEANALYZE", CommandFlags.Modal)]
        public void Analyze()
        {
            var doc = AcadApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var ed = doc.Editor;

            IntegrationManifest manifest; string manifestDir, manifestPath;
            if (!ResolveManifest(ed, true, out manifest, out manifestDir, out manifestPath)) return;
            IntegrationResult result; string outputFolder, stem; double upf;
            if (AnalyzeAndSave(manifest, manifestDir, manifestPath, doc.Database, ed, out result, out outputFolder, out stem, out upf))
                ed.WriteMessage("\nReview with FTFINTEGRATEREVIEW; build the consolidated drawing with FTFINTEGRATEBUILD.");
        }

        /// <summary>Runs the headless comparison over the cache and writes the result + reports.
        /// Returns false (with a message) when there is nothing to analyze or the write failed.</summary>
        private static bool AnalyzeAndSave(IntegrationManifest manifest, string manifestDir, string manifestPath, Database hostDb, Editor ed,
                                           out IntegrationResult result, out string outputFolder, out string stem, out double upf)
        {
            result = null; outputFolder = manifest.ResolvedOutputFolder(manifestDir); stem = StemFor(manifestPath); upf = 1.0;
            var cacheFolder = manifest.ResolvedCacheFolder(manifestDir);

            var missing = new List<string>();
            var sources = IntegrationCacheStore.LoadAll(manifest, cacheFolder, missing);
            if (missing.Count > 0)
                ed.WriteMessage("\n{0} source(s) not yet extracted (run FTFINTEGRATEEXTRACT): {1}", missing.Count, string.Join(", ", missing.Take(10).ToArray()) + (missing.Count > 10 ? " ..." : string.Empty));
            if (sources.Count == 0) { ed.WriteMessage("\nNothing to analyze -- the cache is empty."); return false; }

            var rules = CompareSession.RulesOrNull(hostDb);
            var resolution = CompareProfile.Resolve(manifest.DefaultProfile, manifestDir, CompareSession.PluginDirectory(), rules);
            var profile = resolution.Profile;
            if (rules != null && resolution.Level != "BuiltIn") profile.ApplySurveyDefaultsFrom(rules);

            try { result = new IntegrationEngine(profile).Run(sources); }
            catch (System.Exception ex) { ed.WriteMessage("\nAnalysis failed: {0}", ex.Message); return false; }

            upf = sources.Select(s => s.UnitsPerFoot).FirstOrDefault(u => u > 0);
            if (upf <= 0) upf = 1.0;

            try
            {
                var path = IntegrationResultStore.Save(outputFolder, stem, result, upf);
                ed.WriteMessage("\n{0}", IntegrationReport.Summary(result, upf));
                ed.WriteMessage("\n\nResult: {0}", path);
                ed.WriteMessage("\nReports written beside it ({0}, {1}, {2}).",
                    stem + IntegrationResultStore.SummarySuffix, stem + IntegrationResultStore.ReviewSuffix, stem + IntegrationResultStore.CrossRefSuffix);
                return true;
            }
            catch (IOException ex) { ed.WriteMessage("\nCould not write the result: {0}", ex.Message); return false; }
        }

        /// <summary>Prints the analysis summary, the review queue and the point-number
        /// cross-reference for a manifest's result.</summary>
        [CommandMethod("FTFINTEGRATEREVIEW", CommandFlags.Modal)]
        public void Review()
        {
            var doc = AcadApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var ed = doc.Editor;

            IntegrationManifest manifest; string manifestDir, manifestPath;
            if (!ResolveManifest(ed, true, out manifest, out manifestDir, out manifestPath)) return;
            var outputFolder = manifest.ResolvedOutputFolder(manifestDir);
            var stem = StemFor(manifestPath);

            // Print the reports the analysis already rendered (with the correct units), so REVIEW
            // and the written deliverable never disagree. Fall back to the result JSON if a text
            // report is missing.
            var summaryPath = Path.Combine(outputFolder, stem + IntegrationResultStore.SummarySuffix);
            if (File.Exists(summaryPath))
            {
                ed.WriteMessage("\n{0}", File.ReadAllText(summaryPath));
                var reviewPath = Path.Combine(outputFolder, stem + IntegrationResultStore.ReviewSuffix);
                if (File.Exists(reviewPath)) ed.WriteMessage("\n\n{0}", File.ReadAllText(reviewPath));
                var crossPath = Path.Combine(outputFolder, stem + IntegrationResultStore.CrossRefSuffix);
                if (File.Exists(crossPath)) ed.WriteMessage("\n\n{0}", File.ReadAllText(crossPath));
                return;
            }

            IntegrationResult result;
            try { result = IntegrationResultStore.Load(outputFolder, stem); }
            catch (FileNotFoundException) { ed.WriteMessage("\nNo analysis result yet. Run FTFINTEGRATEANALYZE first."); return; }
            catch (ConfigException ex) { ed.WriteMessage("\n{0}", ex.Message); return; }
            ed.WriteMessage("\n(summary report missing; recomputing in drawing units)\n{0}", IntegrationReport.Summary(result, 1.0));
            ed.WriteMessage("\n\n{0}", IntegrationReport.ReviewQueue(result));
            if (result.PointNumbers.Count > 0) ed.WriteMessage("\n\n{0}", IntegrationReport.CrossReference(result));
        }

        /// <summary>One command for the whole pipeline: pick the folder (or a manifest) once, then
        /// extract every drawing, analyze, show the review summary, and -- when run in a blank drawing
        /// made from the office template -- build the consolidated drawing and QC it. Run again in a
        /// fresh template drawing to resume at BUILD: extraction skips what is already cached and the
        /// analysis is re-read, so nothing is redone and nothing is selected drawing by drawing.</summary>
        [CommandMethod("FTFINTEGRATE", CommandFlags.Modal)]
        public void Orchestrate()
        {
            var doc = AcadApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            var ed = doc.Editor;

            IntegrationManifest manifest; string manifestDir, manifestPath;
            if (!ResolveManifest(ed, true, out manifest, out manifestDir, out manifestPath)) return;

            ed.WriteMessage("\n\n-- EXTRACT --");
            int failed;
            ExtractAll(manifest, manifestDir, doc.Database, ed, out failed);

            ed.WriteMessage("\n\n-- ANALYZE --");
            IntegrationResult result; string outputFolder, stem; double upf;
            if (!AnalyzeAndSave(manifest, manifestDir, manifestPath, doc.Database, ed, out result, out outputFolder, out stem, out upf)) return;

            // BUILD needs a blank drawing from the office template. If this drawing qualifies, go on to
            // build + QC; otherwise stop here with the result ready, so the surveyor opens a fresh
            // template drawing and runs FTFINTEGRATE again (it resumes straight to BUILD).
            var cdoc = CivApp.CivilDocument.GetCivilDocument(doc.Database);
            if (cdoc == null)
            {
                ed.WriteMessage("\n\nAnalysis complete. Open a NEW drawing from your Civil 3D survey template and run FTFINTEGRATE again to build the consolidated drawing (extraction and analysis will not repeat).");
                return;
            }

            ed.WriteMessage("\n\n-- BUILD --");
            if (!IntegrationBuildService.Build(doc, result, outputFolder, stem, true, ed)) return;
            ed.WriteMessage("\n\n-- QC --");
            IntegrationBuildService.Qc(doc, result, ed);
        }

        // ============================================================ shared helpers

        internal static string StemFor(string manifestPath)
        {
            var stem = Path.GetFileNameWithoutExtension(manifestPath);
            return string.IsNullOrWhiteSpace(stem) ? "integration" : stem;
        }

        /// <summary>Resolves a manifest either from a folder of drawings (one pick, the whole batch --
        /// no per-drawing selection) or from an existing manifest JSON. Folder mode writes a manifest
        /// into the folder's own _ftf-integrate output folder and reuses it on later stages, so a
        /// folder picked once drives extract, analyze, review, build and QC.</summary>
        internal static bool ResolveManifest(Editor ed, bool allowFolder, out IntegrationManifest manifest, out string manifestDir, out string manifestPath)
        {
            manifest = null; manifestDir = string.Empty; manifestPath = string.Empty;

            var mode = "Manifest";
            if (allowFolder)
            {
                var kw = new PromptKeywordOptions("\nSource [Folder/Manifest] <Folder>: ", "Folder Manifest") { AllowNone = true };
                kw.Keywords.Default = "Folder";
                var ans = ed.GetKeywords(kw);
                if (ans.Status != PromptStatus.OK && ans.Status != PromptStatus.None) return false;
                mode = ans.Status == PromptStatus.OK ? ans.StringResult : "Folder";
            }

            if (mode == "Folder")
            {
                var typed = ed.GetString(new PromptStringOptions("\nFolder containing the site drawings: ") { AllowSpaces = true });
                if (typed.Status != PromptStatus.OK || string.IsNullOrWhiteSpace(typed.StringResult)) return false;
                var folder = typed.StringResult.Trim().Trim('"');
                if (!Directory.Exists(folder)) { ed.WriteMessage("\nNo such folder: {0}", folder); return false; }
                var outputFolder = Path.Combine(folder, "_ftf-integrate");
                var cacheFolder = Path.Combine(outputFolder, "cache");
                manifest = IntegrationManifest.FromFolder(folder, cacheFolder, outputFolder, CompareProfile.DefaultName);
                if (manifest.Sources.Count == 0) { ed.WriteMessage("\nNo .dwg files directly in {0}.", folder); return false; }
                Directory.CreateDirectory(outputFolder);
                manifestPath = Path.Combine(outputFolder, "integration.json");
                try { File.WriteAllText(manifestPath, manifest.ToJson()); }
                catch (IOException ex) { ed.WriteMessage("\nCould not write the manifest: {0}", ex.Message); return false; }
                manifestDir = outputFolder;
                ed.WriteMessage("\n{0} drawing(s) found in {1}. Manifest: {2}", manifest.Sources.Count, folder, manifestPath);
                return true;
            }

            var open = ed.GetFileNameForOpen(new PromptOpenFileOptions("\nIntegration manifest (JSON)") { Filter = "Integration manifest (*.json)|*.json" });
            if (open.Status != PromptStatus.OK) return false;
            try { manifest = IntegrationManifest.Load(open.StringResult); }
            catch (ConfigException ex) { ed.WriteMessage("\n{0}", ex.Message); return false; }
            catch (IOException ex) { ed.WriteMessage("\n{0}", ex.Message); return false; }
            var problems = new List<string>();
            manifest.Validate(problems);
            if (problems.Count > 0) { ed.WriteMessage("\nManifest problems:\n  {0}", string.Join("\n  ", problems.ToArray())); return false; }
            manifestPath = open.StringResult;
            manifestDir = Path.GetDirectoryName(open.StringResult) ?? string.Empty;
            return true;
        }

        private static string UnitLabel(Database db)
        {
            switch ((int)db.Insunits)
            {
                case 1: return "IN";
                case 2: return "FT";
                case 4: return "MM";
                case 5: return "CM";
                case 6: return "M";
                case 10: return "YD";
                case 21: return "USFT";
                case 22: return "USIN";
                case 23: return "USYD";
                default: return string.Empty;
            }
        }

        /// <summary>Best-effort coordinate-system code from Civil 3D drawing settings. Reflective so
        /// a drawing without a Civil document, or a host API that names the property differently,
        /// yields an empty string rather than failing extraction -- a blank CS never produces a
        /// false cross-source mismatch at analysis time.</summary>
        private static string ReadCoordinateSystem(Database db)
        {
            try
            {
                var civ = Autodesk.Civil.ApplicationServices.CivilDocument.GetCivilDocument(db);
                if (civ == null) return string.Empty;
                var settings = GetProp(civ, "Settings");
                var drawing = GetProp(settings, "DrawingSettings");
                var unitZone = GetProp(drawing, "UnitZoneSettings");
                if (unitZone == null) return string.Empty;
                foreach (var prop in new[] { "CoordinateSystemCode", "Zone", "CoordinateSystemName" })
                {
                    var val = ReadValue(unitZone, prop);
                    if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                }
            }
            catch { /* no Civil document, or a different host API -- CS stays blank */ }
            return string.Empty;
        }

        private static object GetProp(object target, string name)
        {
            if (target == null) return null;
            var p = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            return p != null ? p.GetValue(target, null) : null;
        }

        private static string ReadValue(object target, string name)
        {
            var v = GetProp(target, name);
            if (v == null) return null;
            // Civil 3D property objects often wrap the value under a "Value" member.
            var inner = GetProp(v, "Value");
            var s = (inner ?? v).ToString();
            return s;
        }
    }
}
