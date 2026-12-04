using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using FieldCodes.Compare;

namespace FieldCodes.Integrate
{
    /// <summary>One source drawing in a consolidation run. The drawing is only ever READ; the
    /// consolidated output is a new, separate drawing. Id is a STABLE identity (defaults to the
    /// file stem) so a feature's provenance and the comparison result never depend on the order
    /// the drawings were extracted or analyzed.</summary>
    public sealed class IntegrationSourceSpec
    {
        [JsonProperty("id")] public string Id { get; set; }
        [JsonProperty("name")] public string Name { get; set; }
        /// <summary>Path to the source survey drawing. Read-only input; never modified.</summary>
        [JsonProperty("drawing")] public string Drawing { get; set; }
        /// <summary>Optional classification-profile hint. Integration is geometry-first, so this
        /// only sharpens equivalence/confidence; it is never required to run.</summary>
        [JsonProperty("profile")] public string Profile { get; set; }
    }

    /// <summary>A directory of ~100 traditional survey drawings to consolidate into one
    /// authoritative dataset. JSON, written by hand or generated from a folder scan. The cache
    /// folder holds one extracted dataset per drawing so the N-way comparison runs headless and
    /// memory is bounded to one drawing at a time during extraction.</summary>
    public sealed class IntegrationManifest
    {
        [JsonProperty("defaultProfile")] public string DefaultProfile { get; set; }
        /// <summary>Where extracted per-drawing datasets (*.ftfx.json) are cached. Extraction is
        /// resumable: a drawing whose cache entry exists and still matches the source is skipped.</summary>
        [JsonProperty("cacheFolder")] public string CacheFolder { get; set; }
        /// <summary>Where the analysis result, reports and the consolidated drawing are written.</summary>
        [JsonProperty("outputFolder")] public string OutputFolder { get; set; }
        [JsonProperty("sources")] public List<IntegrationSourceSpec> Sources { get; set; }

        public IntegrationManifest()
        {
            Sources = new List<IntegrationSourceSpec>();
            DefaultProfile = CompareProfile.DefaultName;
        }

        public string IdFor(IntegrationSourceSpec s)
        {
            if (s == null) return string.Empty;
            if (!string.IsNullOrWhiteSpace(s.Id)) return s.Id.Trim();
            return Path.GetFileNameWithoutExtension(s.Drawing ?? string.Empty);
        }

        public string NameFor(IntegrationSourceSpec s)
        {
            if (s == null) return string.Empty;
            if (!string.IsNullOrWhiteSpace(s.Name)) return s.Name.Trim();
            return IdFor(s);
        }

        public string ProfileFor(IntegrationSourceSpec s)
        {
            return s != null && !string.IsNullOrWhiteSpace(s.Profile) ? s.Profile.Trim() : DefaultProfile;
        }

        /// <summary>CacheFolder/OutputFolder resolved against the manifest's own directory when relative.</summary>
        public string ResolvedCacheFolder(string manifestDir) { return Absolute(CacheFolder, manifestDir); }
        public string ResolvedOutputFolder(string manifestDir) { return Absolute(OutputFolder, manifestDir); }
        public string ResolvedDrawing(IntegrationSourceSpec s, string manifestDir) { return Absolute(s != null ? s.Drawing : null, manifestDir); }

        public void Validate(ICollection<string> problems)
        {
            if (Sources == null || Sources.Count == 0) { problems.Add("The manifest lists no source drawings."); return; }
            if (string.IsNullOrWhiteSpace(CacheFolder)) problems.Add("No cacheFolder set (where extracted datasets are stored).");
            if (string.IsNullOrWhiteSpace(OutputFolder)) problems.Add("No outputFolder set (where the result and consolidated drawing go).");
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in Sources)
            {
                var id = IdFor(s);
                if (string.IsNullOrWhiteSpace(id)) problems.Add("A source has no id and no drawing path.");
                else if (!ids.Add(id)) problems.Add("Source id '" + id + "' is used twice. Ids must be unique and stable (they key provenance).");
                if (string.IsNullOrWhiteSpace(s.Drawing)) problems.Add("Source '" + id + "': no drawing path.");
            }
        }

        public string ToJson() { return JsonConvert.SerializeObject(this, Formatting.Indented, CompareJson.Settings); }

        public static IntegrationManifest FromJson(string json)
        {
            IntegrationManifest m;
            try { m = JsonConvert.DeserializeObject<IntegrationManifest>(json, CompareJson.Settings); }
            catch (JsonException ex) { throw new ConfigException("Integration manifest is not valid JSON: " + ex.Message, ex); }
            if (m == null) throw new ConfigException("Integration manifest is empty.");
            if (m.Sources == null) m.Sources = new List<IntegrationSourceSpec>();
            if (string.IsNullOrWhiteSpace(m.DefaultProfile)) m.DefaultProfile = CompareProfile.DefaultName;
            return m;
        }

        public static IntegrationManifest Load(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Integration manifest not found.", path);
            return FromJson(File.ReadAllText(path));
        }

        /// <summary>Builds a manifest from every .dwg directly in a folder, newest ids from file
        /// stems. A convenience for the common "point me at the directory" case.</summary>
        public static IntegrationManifest FromFolder(string drawingsFolder, string cacheFolder, string outputFolder, string defaultProfile)
        {
            var m = new IntegrationManifest
            {
                CacheFolder = cacheFolder,
                OutputFolder = outputFolder,
                DefaultProfile = string.IsNullOrWhiteSpace(defaultProfile) ? CompareProfile.DefaultName : defaultProfile
            };
            if (Directory.Exists(drawingsFolder))
            {
                var files = new List<string>(Directory.GetFiles(drawingsFolder, "*.dwg", SearchOption.TopDirectoryOnly));
                files.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (var f in files)
                    m.Sources.Add(new IntegrationSourceSpec { Id = Path.GetFileNameWithoutExtension(f), Drawing = f });
            }
            return m;
        }

        private static string Absolute(string path, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(baseDir ?? ".", path));
        }
    }
}
