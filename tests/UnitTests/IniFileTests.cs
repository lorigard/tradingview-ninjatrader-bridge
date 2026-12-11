using NinjaTrader.NinjaScript.AddOns;
using Xunit;

namespace WebhookBridge.Tests
{
    /// <summary>Config parsing: one file, global defaults, per-instrument overrides.</summary>
    public class IniFileTests
    {
        private static readonly string[] Sample =
        {
            "# Shared settings",
            "",
            "MaxContracts = 10",
            "TargetRatio=1.5",
            "Note=a=b",                 // value containing '='
            "this line has no equals sign",
            "",
            "[MNQ]",
            "MaxContracts=4",
            "MinStopTicks=6",
            "",
            "[MES]",
            "MaxContracts=2",
        };

        [Fact]
        public void Globals_apply_when_the_instrument_has_no_section()
        {
            var cfg = BridgeIniFile.Parse(Sample, "MCL");
            Assert.Equal("10", cfg["MaxContracts"]);
            Assert.Equal("1.5", cfg["TargetRatio"]);
            Assert.False(cfg.ContainsKey("MinStopTicks"));   // belongs to another instrument
        }

        [Fact]
        public void The_matching_section_overrides_globals_and_adds_its_own_keys()
        {
            var cfg = BridgeIniFile.Parse(Sample, "MNQ");
            Assert.Equal("4", cfg["MaxContracts"]);    // overridden
            Assert.Equal("1.5", cfg["TargetRatio"]);   // inherited
            Assert.Equal("6", cfg["MinStopTicks"]);    // section-only
        }

        [Fact]
        public void Other_instruments_sections_never_leak_in()
        {
            var cfg = BridgeIniFile.Parse(Sample, "MES");
            Assert.Equal("2", cfg["MaxContracts"]);
            Assert.False(cfg.ContainsKey("MinStopTicks"));
        }

        [Fact]
        public void Keys_and_section_names_are_case_insensitive()
        {
            var cfg = BridgeIniFile.Parse(Sample, "mnq");
            Assert.Equal("4", cfg["maxcontracts"]);
        }

        [Fact]
        public void Whitespace_is_trimmed_and_only_the_first_equals_sign_splits()
        {
            var cfg = BridgeIniFile.Parse(Sample, null);
            Assert.Equal("10", cfg["MaxContracts"]);
            Assert.Equal("a=b", cfg["Note"]);
        }

        [Fact]
        public void Comments_blank_lines_and_malformed_lines_are_ignored()
        {
            var cfg = BridgeIniFile.Parse(Sample, null);
            Assert.Equal(3, cfg.Count);   // MaxContracts, TargetRatio, Note
        }

        [Fact]
        public void A_later_duplicate_key_wins()
        {
            var cfg = BridgeIniFile.Parse(new[] { "Risk=100", "Risk=250" }, null);
            Assert.Equal("250", cfg["Risk"]);
        }
    }
}
