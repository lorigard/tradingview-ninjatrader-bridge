using NinjaTrader.NinjaScript.AddOns;
using Xunit;

namespace WebhookBridge.Tests
{
    /// <summary>Instrument table lookups, including the behaviour for symbols it does not know.</summary>
    public class InstrumentMapTests
    {
        [Theory]
        [InlineData("MNQ", "@MNQ", 0.25, 2.0)]
        [InlineData("MES", "@MES", 0.25, 5.0)]
        [InlineData("MCL", "@MCL", 0.01, 100.0)]
        [InlineData("MGC", "@MGC", 0.10, 10.0)]
        public void Known_symbols_resolve_to_instrument_tick_size_and_point_value(
            string symbol, string instrument, double tick, double pointValue)
        {
            string nt;
            Assert.True(BridgeInstrumentMap.TryGetNtInstrument(symbol, out nt));
            Assert.Equal(instrument, nt);
            Assert.Equal(tick, BridgeInstrumentMap.GetTickSize(symbol));
            Assert.Equal(pointValue, BridgeInstrumentMap.GetPointValue(symbol));
        }

        [Fact]
        public void Lookup_is_case_insensitive()
        {
            string nt;
            Assert.True(BridgeInstrumentMap.TryGetNtInstrument("mnq", out nt));
            Assert.Equal("@MNQ", nt);
        }

        [Theory]
        [InlineData("XYZ")]
        [InlineData("")]
        [InlineData(null)]
        public void Unknown_symbols_are_rejected_without_throwing(string symbol)
        {
            string nt;
            Assert.False(BridgeInstrumentMap.TryGetNtInstrument(symbol, out nt));
            Assert.Equal(0, BridgeInstrumentMap.GetPointValue(symbol));   // 0 = "unknown", caller must not size from it
        }

        [Fact]
        public void Every_mapped_tick_value_is_a_positive_dollar_amount()
        {
            foreach (string symbol in new[] { "MNQ", "MES", "MCL", "MYM", "M2K", "MBT", "MGC", "SIL", "NQ", "ES", "CL", "GC" })
            {
                double tickValue = BridgeInstrumentMap.GetTickSize(symbol) * BridgeInstrumentMap.GetPointValue(symbol);
                Assert.True(tickValue > 0, symbol);
            }
        }
    }
}
