using System.IO;
using System.Text;
using Newtonsoft.Json;
using FieldCodes.Compare;

namespace FieldCodes.Integrate
{
    /// <summary>Persists an analysis result and its reports to the output folder, so REVIEW, BUILD
    /// and QC all read back the SAME decision record rather than re-deriving it. Pure file IO.</summary>
    public static class IntegrationResultStore
    {
        public const string ResultExtension = ".ftf-integrate.json";
        public const string SummarySuffix = ".integrate-summary.txt";
        public const string ReviewSuffix = ".integrate-review.txt";
        public const string CrossRefSuffix = ".integrate-pointnumbers.txt";

        public static string ResultPath(string outputFolder, string stem) { return Path.Combine(outputFolder ?? ".", stem + ResultExtension); }

        public static string ToJson(IntegrationResult result) { return JsonConvert.SerializeObject(result, Formatting.Indented, CompareJson.Settings); }

        public static IntegrationResult FromJson(string json)
        {
            var r = JsonConvert.DeserializeObject<IntegrationResult>(json, CompareJson.Settings);
            if (r == null) throw new ConfigException("Integration result is empty.");
            return r;
        }

        public static IntegrationResult Load(string outputFolder, string stem)
        {
            var path = ResultPath(outputFolder, stem);
            if (!File.Exists(path)) throw new FileNotFoundException("Integration result not found. Run the analysis first.", path);
            return FromJson(File.ReadAllText(path));
        }

        /// <summary>Writes the machine-readable result and the three human reports. Returns the
        /// result-file path.</summary>
        public static string Save(string outputFolder, string stem, IntegrationResult result, double unitsPerFoot)
        {
            Directory.CreateDirectory(outputFolder);
            var enc = new UTF8Encoding(true);
            var resultPath = ResultPath(outputFolder, stem);
            File.WriteAllText(resultPath, ToJson(result), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outputFolder, stem + SummarySuffix), IntegrationReport.Summary(result, unitsPerFoot), enc);
            File.WriteAllText(Path.Combine(outputFolder, stem + ReviewSuffix), IntegrationReport.ReviewQueue(result), enc);
            File.WriteAllText(Path.Combine(outputFolder, stem + CrossRefSuffix), IntegrationReport.CrossReference(result), enc);
            return resultPath;
        }
    }
}
