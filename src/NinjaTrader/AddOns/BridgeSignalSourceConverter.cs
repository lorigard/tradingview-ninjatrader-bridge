//
// BridgeSignalSourceConverter.cs — fills the strategy's "Signal Source" dropdown.
//
// The list of source tags is read from a JSON file at render time, so adding a signal source
// is a one-line data change with no recompile.
//

using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>
    /// Supplies the values offered by the strategy's Signal Source property. The list is not
    /// exclusive: a tag can always be typed by hand, whether or not the file exists.
    /// </summary>
    internal class BridgeSignalSourceConverter : TypeConverter
    {
        // A JSON array of source-tag strings, read from the platform's bin\Custom folder.
        private static readonly string SourcesFilePath = Path.Combine(
            NinjaTrader.Core.Globals.UserDataDir, "bin", "Custom", "LgSignalSources.json");

        /// <summary>True: offer a dropdown of known values.</summary>
        public override bool GetStandardValuesSupported(ITypeDescriptorContext ctx) => true;
        /// <summary>False: the dropdown is a convenience; free text is still accepted.</summary>
        public override bool GetStandardValuesExclusive(ITypeDescriptorContext ctx) => false;

        /// <summary>Reads the source tags from the JSON file each time the dropdown opens. A missing or
        /// unreadable file yields just the blank entry instead of an error, so the dialog still works.</summary>
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext ctx)
        {
            var values = new List<string> { "" };
            try
            {
                if (File.Exists(SourcesFilePath))
                {
                    string json = File.ReadAllText(SourcesFilePath);
                    foreach (Match m in Regex.Matches(json, "\"([^\"]+)\""))
                        if (!values.Contains(m.Groups[1].Value))
                            values.Add(m.Groups[1].Value);
                }
            }
            catch { }
            return new StandardValuesCollection(values);
        }
    }
}
