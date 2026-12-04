using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using FieldCodes.Compare;

namespace FieldCodes.Integrate
{
    /// <summary>One source drawing's extracted dataset plus the coordinate context that cannot be
    /// recovered from geometry alone. Written once per drawing (Civil 3D open, one at a time) so the
    /// N-way comparison afterwards is headless and never needs all drawings open at once.</summary>
    public sealed class IntegrationCacheEntry
    {
        public const int CurrentSchema = 1;

        [JsonProperty("schema")] public int Schema { get; set; }
        [JsonProperty("sourceId")] public string SourceId { get; set; }
        [JsonProperty("name")] public string Name { get; set; }
        [JsonProperty("drawingPath")] public string DrawingPath { get; set; }
        [JsonProperty("coordinateSystem")] public string CoordinateSystem { get; set; }
        [JsonProperty("horizontalUnit")] public string HorizontalUnit { get; set; }
        [JsonProperty("verticalUnit")] public string VerticalUnit { get; set; }
        [JsonProperty("verticalDatum")] public string VerticalDatum { get; set; }
        [JsonProperty("unitsPerFoot")] public double UnitsPerFoot { get; set; }
        [JsonProperty("profile")] public string Profile { get; set; }
        [JsonProperty("extractedUtc")] public string ExtractedUtc { get; set; }
        /// <summary>Source file size and last-write stamp at extraction, so a later run can tell
        /// a cache entry is stale (the source drawing changed) and re-extract only that one.</summary>
        [JsonProperty("sourceLengthBytes")] public long SourceLengthBytes { get; set; }
        [JsonProperty("sourceLastWriteUtc")] public string SourceLastWriteUtc { get; set; }
        [JsonProperty("featureCount")] public int FeatureCount { get; set; }
        [JsonProperty("dataset")] public CompareDataset Dataset { get; set; }

        public IntegrationCacheEntry() { Schema = CurrentSchema; UnitsPerFoot = 1.0; }

        public string ToJson() { return JsonConvert.SerializeObject(this, Formatting.Indented, CompareJson.Settings); }

        public static IntegrationCacheEntry FromJson(string json)
        {
            IntegrationCacheEntry e;
            try { e = JsonConvert.DeserializeObject<IntegrationCacheEntry>(json, CompareJson.Settings); }
            catch (JsonException ex) { throw new ConfigException("Cached dataset is not valid JSON: " + ex.Message, ex); }
            if (e == null) throw new ConfigException("Cached dataset is empty.");
            return e;
        }

        /// <summary>Bridges a cached entry to an engine source. The dataset's features carry their
        /// own geometry and classification; coordinate metadata rides alongside for mismatch checks.</summary>
        public IntegrationSource ToSource()
        {
            return new IntegrationSource
            {
                SourceId = SourceId,
                Name = string.IsNullOrEmpty(Name) ? SourceId : Name,
                DrawingPath = DrawingPath,
                CoordinateSystem = CoordinateSystem,
                HorizontalUnit = HorizontalUnit,
                VerticalUnit = VerticalUnit,
                VerticalDatum = VerticalDatum,
                UnitsPerFoot = UnitsPerFoot <= 0 ? 1.0 : UnitsPerFoot,
                Dataset = Dataset
            };
        }

        /// <summary>True when this cache entry no longer matches the source drawing on disk (changed
        /// size or newer write time), so it must be re-extracted. A missing/unknown source is NOT
        /// treated as stale -- the cache is still the best available record of that drawing.</summary>
        public bool IsStaleFor(FileInfo source)
        {
            if (source == null || !source.Exists) return false;
            if (SourceLengthBytes != 0 && SourceLengthBytes != source.Length) return true;
            if (!string.IsNullOrEmpty(SourceLastWriteUtc))
            {
                DateTime stored;
                if (DateTime.TryParse(SourceLastWriteUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out stored))
                {
                    // Second granularity: filesystems and round-trips lose sub-second precision.
                    var current = source.LastWriteTimeUtc;
                    if (Math.Abs((current - stored).TotalSeconds) > 2.0) return true;
                }
            }
            return false;
        }
    }

    /// <summary>Reads and writes the per-drawing cache. Pure file IO -- no CAD -- so extraction can
    /// be validated headlessly and the analysis stage never touches Civil 3D.</summary>
    public static class IntegrationCacheStore
    {
        public const string Extension = ".ftfx.json";

        public static string FileNameFor(string sourceId) { return Sanitize(sourceId) + Extension; }
        public static string PathFor(string cacheFolder, string sourceId) { return Path.Combine(cacheFolder ?? ".", FileNameFor(sourceId)); }

        public static void Save(string cacheFolder, IntegrationCacheEntry entry)
        {
            if (entry == null) throw new ArgumentNullException("entry");
            Directory.CreateDirectory(cacheFolder);
            var path = PathFor(cacheFolder, entry.SourceId);
            File.WriteAllText(path, entry.ToJson(), new UTF8Encoding(false));
        }

        public static bool TryLoad(string cacheFolder, string sourceId, out IntegrationCacheEntry entry)
        {
            entry = null;
            var path = PathFor(cacheFolder, sourceId);
            if (!File.Exists(path)) return false;
            entry = IntegrationCacheEntry.FromJson(File.ReadAllText(path));
            return true;
        }

        /// <summary>Loads every cached source named by the manifest, in manifest order, as engine
        /// sources. Missing entries are reported in <paramref name="missing"/> rather than throwing,
        /// so an incomplete extraction is a clear message, not a crash. (The engine re-sorts by id,
        /// so the order here does not affect the result.)</summary>
        public static List<IntegrationSource> LoadAll(IntegrationManifest manifest, string cacheFolder, ICollection<string> missing)
        {
            var sources = new List<IntegrationSource>();
            foreach (var spec in manifest.Sources)
            {
                var id = manifest.IdFor(spec);
                IntegrationCacheEntry entry;
                if (!TryLoad(cacheFolder, id, out entry))
                {
                    if (missing != null) missing.Add(id);
                    continue;
                }
                var src = entry.ToSource();
                if (string.IsNullOrEmpty(src.Name)) src.Name = manifest.NameFor(spec);
                sources.Add(src);
            }
            return sources;
        }

        /// <summary>A file-name-safe form of a source id. Ids are typically file stems; this keeps
        /// distinct ids distinct while removing path and reserved characters.</summary>
        public static string Sanitize(string id)
        {
            if (string.IsNullOrEmpty(id)) return "_";
            var sb = new StringBuilder(id.Length);
            foreach (var ch in id)
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
            var s = sb.ToString().Trim();
            return s.Length == 0 ? "_" : s;
        }
    }
}
