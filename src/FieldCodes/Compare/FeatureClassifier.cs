using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FieldCodes.Compare
{
    /// <summary>
    /// Decides what physical feature a drawing object represents, from every source of
    /// evidence the profile knows how to read: the description code, the block name,
    /// key words in descriptions / attributes / labels, and the layer. Each agreeing
    /// source raises confidence; disagreeing sources (layer says storm, code says
    /// sanitary) are a CONFLICT -- the strongest wins but the feature is marked so any
    /// match it takes part in goes to review rather than being accepted silently.
    ///
    /// No evidence at all is UNKNOWN. An unknown feature is never matched and never
    /// declared missing: it is reported as not evaluated, with the layer or block the
    /// profile would need to map.
    /// </summary>
    public sealed class FeatureClassifier
    {
        private const double CodeWeight = 1.0;
        private const double BlockWeight = 0.9;
        private const double KeywordWeight = 0.8;
        private const double LayerWeight = 0.6;

        private readonly CompareProfile _profile;
        private readonly List<CategoryRule> _points;
        private readonly List<CategoryRule> _lines;
        private static readonly Dictionary<string, Regex> PhraseCache = new Dictionary<string, Regex>(StringComparer.Ordinal);

        public FeatureClassifier(CompareProfile profile)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            _profile = profile;
            _points = profile.Categories.Where(c => c.Enabled && c.Kind == FeatureKind.Point).ToList();
            _lines = profile.Categories.Where(c => c.Enabled && c.Kind == FeatureKind.Line).ToList();
        }

        private sealed class Score
        {
            public CategoryRule Category;
            public double Total;
            public bool Code, Block, Keyword, Layer;
            public int LayerSpecificity, BlockSpecificity;
            public int Types { get { return (Code ? 1 : 0) + (Block ? 1 : 0) + (Keyword ? 1 : 0) + (Layer ? 1 : 0); } }
            public bool Specific { get { return Code || Block || Keyword; } }
            public string Evidence
            {
                get
                {
                    var parts = new List<string>();
                    if (Code) parts.Add("code");
                    if (Block) parts.Add("block");
                    if (Keyword) parts.Add("keyword");
                    if (Layer) parts.Add("layer");
                    return string.Join("+", parts.ToArray());
                }
            }
        }

        /// <summary>Classifies and stores the result on the feature. Annotation is not
        /// classified here -- it inherits from the feature it belongs to.</summary>
        public FeatureClass Classify(CompareFeature f)
        {
            if (f == null) throw new ArgumentNullException("f");
            if (f.Kind == FeatureKind.Annotation)
            {
                f.Class = new FeatureClass { Category = string.Empty, System = "ANNOTATION", Confidence = 1.0, Evidence = "annotation" };
                return f.Class;
            }

            var rules = f.Kind == FeatureKind.Point ? _points : _lines;
            var code = CodeOf(f.Description);
            var text = SearchText(f);
            var scores = new List<Score>();

            foreach (var rule in rules)
            {
                var map = rule.For(f.Source);
                var s = new Score { Category = rule };
                if (code != null && map.Codes.Any(c => string.Equals(StripDigits(c), code, StringComparison.OrdinalIgnoreCase))) { s.Code = true; s.Total += CodeWeight; }
                if (!string.IsNullOrEmpty(f.BlockName) && Wildcard.MatchesAny(map.Blocks, f.BlockName)) { s.Block = true; s.Total += BlockWeight; s.BlockSpecificity = Specificity(map.Blocks, f.BlockName); }
                if (text.Length > 0 && map.Keywords.Any(k => ContainsPhrase(text, k))) { s.Keyword = true; s.Total += KeywordWeight; }
                if (Wildcard.MatchesAny(map.Layers, f.Layer)) { s.Layer = true; s.Total += LayerWeight; s.LayerSpecificity = Specificity(map.Layers, f.Layer); }
                if (s.Total > 0) scores.Add(s);
            }

            if (scores.Count == 0)
            {
                f.Class = FeatureClass.Unknown(UnknownReason(f, code));
                return f.Class;
            }

            // Highest score wins; ties broken by the more specific evidence, then by
            // profile order so the result is deterministic.
            scores.Sort((a, b) =>
            {
                var byTotal = b.Total.CompareTo(a.Total);
                if (byTotal != 0) return byTotal;
                var bySpecific = b.Specific.CompareTo(a.Specific);
                if (bySpecific != 0) return bySpecific;
                var byPattern = (b.LayerSpecificity + b.BlockSpecificity).CompareTo(a.LayerSpecificity + a.BlockSpecificity);
                if (byPattern != 0) return byPattern;
                return rules.IndexOf(a.Category).CompareTo(rules.IndexOf(b.Category));
            });

            var best = scores[0];
            var conflict = false;
            string conflictNote = null;
            if (scores.Count > 1)
            {
                var second = scores[1];
                var secondIsOnlyLayer = second.Layer && !second.Specific;
                var bestIsOnlyLayer = best.Layer && !best.Specific;
                // Specific evidence beats a generic layer wildcard that another category
                // of the SAME system also claims (a CB block on the storm structures
                // layer); between two layer wildcards the clearly more specific pattern
                // wins (*CURB*BACK* over *CURB*). A code that says storm on a layer that
                // says sanitary is a real disagreement and stays one.
                var sameSystem = string.Equals(best.Category.System, second.Category.System, StringComparison.OrdinalIgnoreCase);
                var patternDecides = bestIsOnlyLayer && secondIsOnlyLayer && best.LayerSpecificity >= second.LayerSpecificity + 2;
                var blockDecides = best.Block && second.Block && !best.Code && !second.Code && best.BlockSpecificity >= second.BlockSpecificity + 2 && best.Total >= second.Total;
                if (!(best.Specific && secondIsOnlyLayer && sameSystem) && !patternDecides && !blockDecides)
                {
                    conflict = true;
                    conflictNote = "also matches " + second.Category.Key + " by " + second.Evidence;
                }
            }

            var confidence = best.Types >= 3 ? 0.95 : best.Types == 2 ? 0.9 : 0.8;
            if (conflict) confidence = Math.Min(confidence, 0.5);

            f.Class = new FeatureClass
            {
                Category = best.Category.Key,
                System = best.Category.System,
                Confidence = confidence,
                Conflict = conflict,
                Evidence = best.Evidence + (conflictNote == null ? string.Empty : "; " + conflictNote)
            };
            return f.Class;
        }

        public void ClassifyAll(CompareDataset dataset)
        {
            if (dataset == null) return;
            foreach (var f in dataset.Features) Classify(f);
        }

        /// <summary>Literal (non-wildcard) characters in the most specific matching pattern.</summary>
        private static int Specificity(IEnumerable<string> patterns, string text)
        {
            var best = 0;
            foreach (var p in patterns)
            {
                if (!Wildcard.Matches(p, text)) continue;
                var literal = p.Replace("*", string.Empty).Replace("?", string.Empty).Trim().Length;
                if (literal > best) best = literal;
            }
            return best;
        }

        private static string UnknownReason(CompareFeature f, string code)
        {
            var sb = new StringBuilder();
            sb.Append("not mapped in profile: layer '").Append(f.Layer ?? string.Empty).Append('\'');
            if (!string.IsNullOrEmpty(f.BlockName)) sb.Append(", block '").Append(f.BlockName).Append('\'');
            if (!string.IsNullOrEmpty(code)) sb.Append(", code '").Append(code).Append('\'');
            return sb.ToString();
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>The leading code of a description with trailing digits removed:
        /// "SDMH1 1234" → SDMH, "PP 1234 DEAD" → PP, "EC2" → EC. Null when empty.</summary>
        public static string CodeOf(string description)
        {
            if (string.IsNullOrWhiteSpace(description)) return null;
            var first = description.Trim().Split(new[] { ' ', '\t', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)[0];
            return StripDigits(first);
        }

        internal static string StripDigits(string token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            var end = token.Length;
            while (end > 0 && char.IsDigit(token[end - 1])) end--;
            return end == 0 ? token : token.Substring(0, end);
        }

        /// <summary>Generic words that carry no feature identity (status, source, bookkeeping).
        /// They are dropped so two features are never called "the same" on them alone.</summary>
        private static readonly HashSet<string> GenericTokens = new HashSet<string>(StringComparer.Ordinal)
        {
            "E","EX","EXIST","EXISTING","PROP","PROPOSED","ABAN","ABANDONED","REM","REMOVE",
            "PMX","SUE","T2","T2U","CONSULTANT","SURVEY","FIELD","TOPO","EXIST",
            "V","C","L","P","PT","PNT","POINT","POINTS","NODE","NODES","LAYER","DWG","XREF",
            "THE","AND","OF","NO","NUM","NUMBER","NAME","ID","TAG","HANDLE","DESC","CODE",
            "NEW","OLD","TEMP","MISC","GENERAL","GEN","STD","TYP","DETAIL","REF"
        };

        /// <summary>
        /// The identity-bearing words a feature carries, from EVERY source (description/code,
        /// block name, attribute values, layer), normalised to upper case, split on non-alphanumerics,
        /// with pure numbers and generic bookkeeping words removed. Used geometry-first: when two
        /// spatially coincident features share a distinctive token they are plausibly the same
        /// physical feature even if neither classifies and their layers differ. This never gates
        /// eligibility and never, on its own, suppresses anything -- it only raises coincident
        /// features for review.
        /// </summary>
        public static HashSet<string> IdentityTokens(CompareFeature f)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (f == null) return set;
            void AddFrom(string s)
            {
                if (string.IsNullOrEmpty(s)) return;
                foreach (var raw in Regex.Split(s.ToUpperInvariant(), "[^A-Z0-9]+"))
                {
                    if (raw.Length < 2) continue;
                    if (GenericTokens.Contains(raw)) continue;
                    var allDigits = true;
                    foreach (var ch in raw) if (!char.IsDigit(ch)) { allDigits = false; break; }
                    if (allDigits) continue;
                    set.Add(raw);
                    var stripped = StripDigits(raw);               // WV12 -> WV, SSMH3 -> SSMH
                    if (!string.IsNullOrEmpty(stripped) && stripped.Length >= 2 && !GenericTokens.Contains(stripped)) set.Add(stripped);
                }
            }
            AddFrom(f.Description);
            AddFrom(f.BlockName);
            AddFrom(f.Layer);
            // Attribute VALUES carry identity (a structure id, a size, a label); the tag names
            // ("ASSET", "RIM", "DESC") are generic bookkeeping and would create false matches.
            if (f.Attributes != null)
                foreach (var kv in f.Attributes) AddFrom(kv.Value);
            return set;
        }

        /// <summary>Distinctive layer/name tokens that name a utility SYSTEM, so an unmapped
        /// consultant object can still be placed in a system from the evidence it carries (its
        /// layer "V-STRM-PNT" or its code "SDCB"). Only tokens that are unambiguous on their own
        /// are listed, so this never guesses a system from a stray two-letter fragment.</summary>
        private static readonly KeyValuePair<string, string>[] SystemLayerTokens =
        {
            new KeyValuePair<string,string>("STRM","STORM"), new KeyValuePair<string,string>("STORM","STORM"),
            new KeyValuePair<string,string>("STMDR","STORM"), new KeyValuePair<string,string>("STRMDR","STORM"),
            new KeyValuePair<string,string>("SSWR","SANITARY"), new KeyValuePair<string,string>("SANI","SANITARY"),
            new KeyValuePair<string,string>("SAN","SANITARY"), new KeyValuePair<string,string>("SEWER","SANITARY"), new KeyValuePair<string,string>("SEW","SANITARY"),
            new KeyValuePair<string,string>("WATR","WATER"), new KeyValuePair<string,string>("WATER","WATER"), new KeyValuePair<string,string>("WTR","WATER"),
            new KeyValuePair<string,string>("GAS","GAS"), new KeyValuePair<string,string>("NGAS","GAS"),
            new KeyValuePair<string,string>("POWR","POWER"), new KeyValuePair<string,string>("POWER","POWER"), new KeyValuePair<string,string>("ELEC","POWER"), new KeyValuePair<string,string>("UELE","POWER"),
            new KeyValuePair<string,string>("COMM","COMM"), new KeyValuePair<string,string>("TELE","COMM"), new KeyValuePair<string,string>("FIBER","COMM"), new KeyValuePair<string,string>("FIBR","COMM"), new KeyValuePair<string,string>("CATV","COMM"),
        };

        /// <summary>The utility system an unmapped feature most likely belongs to, inferred from its
        /// layer first (the strongest evidence: V-STRM-PNT -&gt; STORM) and then from its code prefix
        /// (SDCB -&gt; STORM, SSMH -&gt; SANITARY, WTV/WTFH -&gt; WATER). Null when nothing names a system,
        /// so a topo-layered object is never forced into one. Used to confirm, geometry-first, that
        /// a coincident consultant object is our feature's equivalent without any profile mapping.</summary>
        public static string SystemHint(CompareFeature f)
        {
            if (f == null) return null;
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(f.Layer))
                foreach (var t in Regex.Split(f.Layer.ToUpperInvariant(), "[^A-Z0-9]+"))
                    if (t.Length >= 3) tokens.Add(t);
            foreach (var pair in SystemLayerTokens)
                if (tokens.Contains(pair.Key)) return pair.Value;

            var code = CodeOf(f.Description);
            if (!string.IsNullOrEmpty(code))
            {
                var up = code.ToUpperInvariant();
                if (up.StartsWith("SD") || up.StartsWith("STM") || up.StartsWith("STRM")) return "STORM";
                if (up.StartsWith("SS") || up.StartsWith("SAN") || up.StartsWith("SEW")) return "SANITARY";
                if (up.StartsWith("WT") || up.StartsWith("WV") || up.StartsWith("WF") || up.StartsWith("FH") || up.StartsWith("HYD") || up.StartsWith("WM")) return "WATER";
            }
            return null;
        }

        /// <summary>True when two features share at least one distinctive identity token -- the
        /// geometry-first signal that a coincident pair may be the same feature regardless of layer
        /// or entity type (a "WATER VALVE" description beside a block named "WATER-VALVE").</summary>
        public static bool ShareIdentity(CompareFeature a, CompareFeature b)
        {
            var ta = IdentityTokens(a);
            if (ta.Count == 0) return false;
            ta.IntersectWith(IdentityTokens(b));
            return ta.Count > 0;
        }

        private static string SearchText(CompareFeature f)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(f.Description)) sb.Append(f.Description).Append(' ');
            if (!string.IsNullOrEmpty(f.BlockName)) sb.Append(f.BlockName.Replace('_', ' ').Replace('-', ' ')).Append(' ');
            if (f.Attributes != null)
                foreach (var kv in f.Attributes) sb.Append(kv.Key).Append(' ').Append(kv.Value).Append(' ');
            return sb.ToString().ToUpperInvariant();
        }

        /// <summary>Whole-word phrase match, case-insensitive: "STORM MH" is found in
        /// "EX STORM MH RIM 123" but "CB" is not found in "CURB".</summary>
        public static bool ContainsPhrase(string text, string phrase)
        {
            if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(phrase)) return false;
            Regex regex;
            lock (PhraseCache)
            {
                if (!PhraseCache.TryGetValue(phrase, out regex))
                {
                    var words = phrase.Trim().ToUpperInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape).ToArray();
                    regex = new Regex("(^|[^A-Z0-9])" + string.Join("[\\s_\\-]+", words) + "([^A-Z0-9]|$)", RegexOptions.CultureInvariant);
                    PhraseCache[phrase] = regex;
                }
            }
            return regex.IsMatch(text.ToUpperInvariant());
        }
    }
}
