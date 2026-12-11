//
// BridgeTradeMath.cs — the arithmetic behind every order the bridge places.
//
// Everything here is a pure function: numbers in, numbers out, no NinjaTrader types and no
// state. That is deliberate. Position sizing and price calculation are where a mistake costs
// money, so they are kept apart from the platform code and covered by unit tests that run
// anywhere (see tests/UnitTests).
//
// Conventions
//   isBuy        true for a long trade, false for a short
//   slDistance   absolute price distance between entry and stop, always positive
//   buffers      whole ticks; a stop buffer moves the stop further from entry (more room),
//                a target buffer moves the target closer to entry (easier fill)
//   Prices returned are NOT rounded to the tick grid; the caller rounds with the instrument.
//

using System;

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>Pure sizing and price calculations used by the bridge's order path.</summary>
    public static class BridgeTradeMath
    {
        /// <summary>
        /// Decides how many contracts to trade.
        /// A positive <paramref name="payloadQty"/> is an explicit request and is only capped.
        /// Otherwise quantity is sized so that hitting the stop loses at most
        /// <paramref name="maxDollarRisk"/>: floor(risk / (stop distance x point value)).
        /// </summary>
        /// <returns>At least 1 and at most <paramref name="maxContracts"/>.</returns>
        /// <remarks>
        /// The floor of 1 means a single contract can exceed the dollar risk when the stop is
        /// very wide. The bridge accepts that rather than skip the trade; the account-level risk
        /// guard is the backstop.
        /// </remarks>
        public static int ComputeQuantity(int payloadQty, double slPoints, double pointValue,
                                          double maxDollarRisk, int maxContracts)
        {
            if (payloadQty > 0)
                return Math.Min(maxContracts, payloadQty);

            if (slPoints > 0 && pointValue > 0)
                return Math.Min(maxContracts, Math.Max(1, (int)Math.Floor(maxDollarRisk / (slPoints * pointValue))));

            return 1;
        }

        /// <summary>
        /// Splits a total quantity across three scale-out legs according to a ratio such as
        /// "8:4:3". The second and third legs get the floor of their share and the first leg takes
        /// the remainder, so rounding never short-changes the first target. With a descending ratio
        /// such as the default, the first target carries the most contracts.
        /// </summary>
        /// <param name="totalQty">Contracts to distribute. Needs to be 3 or more for every leg to get
        /// a contract without exceeding the total.</param>
        /// <param name="splitRatio">Colon-separated weights. Unparseable input falls back to 8:4:3.</param>
        /// <returns>Three quantities, each at least 1, summing to <paramref name="totalQty"/> when it is 3 or more.</returns>
        public static int[] ComputeLegQuantities(int totalQty, string splitRatio)
        {
            string[] parts = (splitRatio ?? "8:4:3").Split(':');
            double[] ratios = new double[3];
            double sum = 0;
            for (int i = 0; i < 3 && i < parts.Length; i++)
            {
                double.TryParse(parts[i], System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture, out ratios[i]);
                sum += ratios[i];
            }
            if (sum <= 0) { ratios[0] = 8; ratios[1] = 4; ratios[2] = 3; sum = 15; }

            int[] qtys = new int[3];
            qtys[1] = (int)Math.Floor(totalQty * ratios[1] / sum);
            qtys[2] = (int)Math.Floor(totalQty * ratios[2] / sum);
            qtys[0] = totalQty - qtys[1] - qtys[2];  // remainder to the first leg

            // Every leg needs at least one contract to have a bracket at all.
            if (qtys[0] < 1) qtys[0] = 1;
            if (qtys[1] < 1) qtys[1] = 1;
            if (qtys[2] < 1) qtys[2] = 1;

            // Enforcing the minimum can overshoot the total; give back from the furthest leg first.
            while (qtys[0] + qtys[1] + qtys[2] > totalQty)
            {
                if      (qtys[2] > 1) qtys[2]--;
                else if (qtys[1] > 1) qtys[1]--;
                else if (qtys[0] > 1) qtys[0]--;
                else break;
            }
            return qtys;
        }

        /// <summary>
        /// Price of a profit target placed at a multiple of the stop distance from
        /// <paramref name="anchorPrice"/>, pulled back toward entry by the target buffer.
        /// </summary>
        /// <param name="anchorPrice">Signal entry price, or the average fill once known.</param>
        /// <param name="rewardRisk">Target distance as a multiple of the stop distance (R).</param>
        public static double TargetPrice(double anchorPrice, bool isBuy, double slDistance,
                                         double rewardRisk, int bufferTicks, double tickSize)
        {
            double dir       = isBuy ? 1.0 : -1.0;   // direction of profit
            double bufferDir = isBuy ? -1.0 : 1.0;   // direction that makes the target easier to reach
            return anchorPrice + dir * slDistance * rewardRisk + bufferDir * bufferTicks * tickSize;
        }

        /// <summary>Moves a stop price further from entry by the stop buffer.</summary>
        public static double BufferedStopPrice(double stopPrice, bool isBuy, int bufferTicks, double tickSize)
        {
            double bufferDir = isBuy ? -1.0 : 1.0;   // below a long's stop, above a short's
            return stopPrice + bufferDir * bufferTicks * tickSize;
        }

        /// <summary>
        /// Stop price re-anchored to the actual fill: the signal's stop distance measured from
        /// where the entry really filled, plus the stop buffer. Keeps the risk per contract equal
        /// to what was sized for, even when the fill slips from the signal price.
        /// </summary>
        public static double StopPriceFromFill(double fillPrice, bool isBuy, double slDistance,
                                               int bufferTicks, double tickSize)
        {
            double dir       = isBuy ? 1.0 : -1.0;
            double bufferDir = isBuy ? -1.0 : 1.0;
            return fillPrice - dir * slDistance + bufferDir * bufferTicks * tickSize;
        }

        /// <summary>
        /// Stop price for the breakeven move: the average entry price plus an offset in the
        /// profitable direction, so a stopped-out remainder still covers costs.
        /// </summary>
        public static double BreakevenStopPrice(double entryAvgPrice, bool isBuy, int offsetTicks, double tickSize)
        {
            double offsetPrice = offsetTicks * tickSize;
            return entryAvgPrice + (isBuy ? offsetPrice : -offsetPrice);
        }

        /// <summary>
        /// Stop price for the trailing move: a percentage of the way from entry to the leg's
        /// target. Works for both directions because the distance carries its own sign.
        /// </summary>
        /// <param name="percentOfDistance">50 places the stop halfway between entry and target.</param>
        public static double TrailStopPrice(double entryAvgPrice, double targetPrice, double percentOfDistance)
        {
            double pct = percentOfDistance / 100.0;
            return entryAvgPrice + pct * (targetPrice - entryAvgPrice);
        }

        /// <summary>
        /// True when <paramref name="time"/> falls inside the window. The start is inclusive and
        /// the end exclusive. A window whose start is later than its end crosses midnight.
        /// </summary>
        public static bool IsWithinWindow(TimeSpan time, TimeSpan start, TimeSpan end)
        {
            if (start <= end) return time >= start && time < end;
            return time >= start || time < end;  // midnight-crossing window
        }
    }
}
