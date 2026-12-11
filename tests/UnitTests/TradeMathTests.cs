using System;
using System.Linq;
using NinjaTrader.NinjaScript.AddOns;
using Xunit;

namespace WebhookBridge.Tests
{
    /// <summary>
    /// Sizing and price calculations. Prices use a 0.25 tick, as on MNQ and MES.
    /// </summary>
    public class TradeMathTests
    {
        private const double Tick = 0.25;

        // ── Quantity ─────────────────────────────────────────────────────────

        [Theory]
        [InlineData(3, 10, 3)]     // explicit quantity is honoured
        [InlineData(25, 10, 10)]   // ...but never above the contract cap
        public void Explicit_payload_quantity_is_capped_not_resized(int payloadQty, int maxContracts, int expected)
        {
            Assert.Equal(expected, BridgeTradeMath.ComputeQuantity(payloadQty, 10, 2, 200, maxContracts));
        }

        [Theory]
        [InlineData(10.0, 2.0, 200.0, 10)]   // $20 risk per contract -> 10 contracts
        [InlineData(12.5, 2.0, 200.0, 8)]    // $25 risk per contract -> 8 contracts
        [InlineData(13.0, 2.0, 200.0, 7)]    // $26 risk per contract -> 7.69 floors to 7, never rounds up
        public void Quantity_is_sized_from_dollar_risk_and_floored(double slPoints, double pointValue, double risk, int expected)
        {
            Assert.Equal(expected, BridgeTradeMath.ComputeQuantity(0, slPoints, pointValue, risk, 50));
        }

        [Fact]
        public void A_stop_too_wide_for_the_risk_budget_still_trades_one_contract()
        {
            // $300 risk per contract against a $200 budget: floor gives 0, the minimum is 1.
            Assert.Equal(1, BridgeTradeMath.ComputeQuantity(0, 150, 2, 200, 10));
        }

        [Fact]
        public void Sized_quantity_respects_the_contract_cap()
        {
            Assert.Equal(10, BridgeTradeMath.ComputeQuantity(0, 5, 2, 1000, 10));   // 100 by risk, capped
        }

        [Theory]
        [InlineData(0.0, 2.0)]   // no stop distance
        [InlineData(10.0, 0.0)]  // unknown point value
        public void Missing_inputs_fall_back_to_one_contract_instead_of_dividing_by_zero(double slPoints, double pointValue)
        {
            Assert.Equal(1, BridgeTradeMath.ComputeQuantity(0, slPoints, pointValue, 200, 10));
        }

        // ── Scale-out leg split ──────────────────────────────────────────────

        [Theory]
        [InlineData(15, "8:4:3", 8, 4, 3)]   // divides exactly
        [InlineData(10, "8:4:3", 6, 2, 2)]   // second and third legs floor, remainder to the first
        [InlineData(7,  "8:4:3", 5, 1, 1)]
        [InlineData(4,  "8:4:3", 2, 1, 1)]   // third leg floors to 0, is raised to 1, first leg gives one back
        [InlineData(3,  "8:4:3", 1, 1, 1)]   // smallest total that can fill three legs
        [InlineData(9,  "1:1:1", 3, 3, 3)]
        [InlineData(10, "1:1:1", 4, 3, 3)]
        public void Legs_follow_the_ratio_with_the_remainder_on_leg_one(int total, string ratio, int l0, int l1, int l2)
        {
            Assert.Equal(new[] { l0, l1, l2 }, BridgeTradeMath.ComputeLegQuantities(total, ratio));
        }

        [Fact]
        public void Every_total_from_3_to_40_is_fully_allocated_with_no_empty_leg()
        {
            foreach (string ratio in new[] { "8:4:3", "1:1:1", "5:3:2", "1:2:3" })
            {
                for (int total = 3; total <= 40; total++)
                {
                    int[] legs = BridgeTradeMath.ComputeLegQuantities(total, ratio);
                    Assert.Equal(total, legs.Sum());          // never trades more or fewer than sized
                    Assert.All(legs, q => Assert.True(q >= 1));
                }
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not-a-ratio")]
        [InlineData("0:0:0")]
        public void An_unusable_ratio_falls_back_to_the_default_split(string ratio)
        {
            Assert.Equal(new[] { 8, 4, 3 }, BridgeTradeMath.ComputeLegQuantities(15, ratio));
        }

        // ── Prices ───────────────────────────────────────────────────────────

        [Fact]
        public void Target_sits_at_the_R_multiple_pulled_toward_entry_by_the_buffer()
        {
            // 10 point stop, 1.5R target = 15 points, 2 tick buffer = 0.5 points.
            Assert.Equal(20014.50, BridgeTradeMath.TargetPrice(20000, true, 10, 1.5, 2, Tick));    // long: below the raw target
            Assert.Equal(19985.50, BridgeTradeMath.TargetPrice(20000, false, 10, 1.5, 2, Tick));   // short: above the raw target
        }

        [Fact]
        public void Stop_buffer_moves_the_stop_away_from_entry()
        {
            Assert.Equal(19989.25, BridgeTradeMath.BufferedStopPrice(19990, true, 3, Tick));    // long stop moves down
            Assert.Equal(20010.75, BridgeTradeMath.BufferedStopPrice(20010, false, 3, Tick));   // short stop moves up
        }

        [Fact]
        public void Stop_from_fill_keeps_the_signal_stop_distance_from_the_real_fill()
        {
            // Signal said 20000 with a 10 point stop; the fill slipped one point to 20001.
            Assert.Equal(19990.25, BridgeTradeMath.StopPriceFromFill(20001, true, 10, 3, Tick));
            Assert.Equal(20011.75, BridgeTradeMath.StopPriceFromFill(20001, false, 10, 3, Tick));
        }

        [Fact]
        public void Zero_buffers_leave_prices_exactly_on_the_R_multiple()
        {
            Assert.Equal(20020.0, BridgeTradeMath.TargetPrice(20000, true, 10, 2.0, 0, Tick));
            Assert.Equal(19990.0, BridgeTradeMath.StopPriceFromFill(20000, true, 10, 0, Tick));
        }

        [Fact]
        public void Breakeven_stop_locks_in_the_offset_on_the_profitable_side()
        {
            Assert.Equal(20001.75, BridgeTradeMath.BreakevenStopPrice(20000, true, 7, Tick));
            Assert.Equal(19998.25, BridgeTradeMath.BreakevenStopPrice(20000, false, 7, Tick));
        }

        [Fact]
        public void Trail_stop_is_a_percentage_of_the_way_from_entry_to_target()
        {
            Assert.Equal(20020.0, BridgeTradeMath.TrailStopPrice(20000, 20040, 50));   // long, halfway
            Assert.Equal(19980.0, BridgeTradeMath.TrailStopPrice(20000, 19960, 50));   // short, halfway
            Assert.Equal(20000.0, BridgeTradeMath.TrailStopPrice(20000, 20040, 0));    // 0% is the entry price
        }

        // ── Session windows ──────────────────────────────────────────────────

        [Theory]
        [InlineData("09:30", true)]    // start is inclusive
        [InlineData("12:00", true)]
        [InlineData("16:44", true)]
        [InlineData("16:45", false)]   // end is exclusive
        [InlineData("09:29", false)]
        public void Same_day_window(string time, bool expected)
        {
            Assert.Equal(expected, BridgeTradeMath.IsWithinWindow(
                TimeSpan.Parse(time), new TimeSpan(9, 30, 0), new TimeSpan(16, 45, 0)));
        }

        [Theory]
        [InlineData("22:00", true)]
        [InlineData("23:59", true)]
        [InlineData("00:00", true)]
        [InlineData("01:59", true)]
        [InlineData("02:00", false)]
        [InlineData("12:00", false)]
        public void Window_that_crosses_midnight(string time, bool expected)
        {
            Assert.Equal(expected, BridgeTradeMath.IsWithinWindow(
                TimeSpan.Parse(time), new TimeSpan(22, 0, 0), new TimeSpan(2, 0, 0)));
        }

        [Fact]
        public void Evening_window_ending_at_midnight_covers_the_evening_only()
        {
            var start = new TimeSpan(18, 0, 0);
            var end   = TimeSpan.Zero;   // "00:00" as written in the config file
            Assert.True(BridgeTradeMath.IsWithinWindow(new TimeSpan(23, 0, 0), start, end));
            Assert.False(BridgeTradeMath.IsWithinWindow(new TimeSpan(12, 0, 0), start, end));
        }
    }
}
