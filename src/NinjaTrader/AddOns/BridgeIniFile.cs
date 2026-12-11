//
// BridgeIniFile.cs — reader for the bridge's shared configuration file.
//
// Format
//   # comment
//   Key=Value              global setting
//   [MNQ]                  start of a per-instrument section
//   Key=Value              overrides the global value for that instrument only
//
// The parser is separate from the strategy so the override rules can be unit-tested without
// NinjaTrader or a file on disk.
//

using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>Parses bridge configuration text into one flat, already-merged set of settings.</summary>
    public static class BridgeIniFile
    {
        /// <summary>
        /// Returns the settings that apply to one instrument: every global key, with any key
        /// from the matching <c>[section]</c> laid over the top. Other sections are ignored.
        /// </summary>
        /// <param name="lines">The file's lines, in order.</param>
        /// <param name="sectionName">Instrument whose section should override the globals.
        /// Matched case-insensitively; null or empty means globals only.</param>
        /// <returns>A case-insensitive key/value map. Values are trimmed and left as text;
        /// the caller converts each one to its own type.</returns>
        public static Dictionary<string, string> Parse(IEnumerable<string> lines, string sectionName)
        {
            var cfg    = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var symCfg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string currentSection = null;

            foreach (var line in lines)
            {
                var t = line.Trim();
                if (t.StartsWith("#") || t.Length == 0) continue;

                if (t.StartsWith("[") && t.EndsWith("]"))
                {
                    currentSection = t.Substring(1, t.Length - 2).Trim();
                    continue;
                }

                if (!t.Contains("=")) continue;

                // Split on the first '=' only, so a value may itself contain '='.
                int idx = t.IndexOf('=');
                string key = t.Substring(0, idx).Trim();
                string val = t.Substring(idx + 1).Trim();

                if (currentSection == null)
                    cfg[key] = val;
                else if (string.Equals(currentSection, sectionName, StringComparison.OrdinalIgnoreCase))
                    symCfg[key] = val;
            }

            // Merge: the instrument's section overrides the globals.
            foreach (var kv in symCfg) cfg[kv.Key] = kv.Value;
            return cfg;
        }
    }
}
