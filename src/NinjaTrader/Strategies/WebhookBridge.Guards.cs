//
// WebhookBridge.Guards.cs — the gates a signal must pass before an order is placed.
//
// Risk guard     account-level: profit lock, trailing drawdown, daily loss limit
// Trend filter   optional, driven by the trend label the signal carries
// Session filter optional time-of-day windows for sources that do not filter themselves
//
// Every check returns null to allow the trade, or a readable reason that is logged, so a
// blocked signal is always explained. In Semi mode the risk guard's reason is also shown in
// the confirmation dialog.
//

using System;
using System.Linq;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.AddOns;

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class WebhookBridge
    {
        /// <summary>Returns the account this instance trades, or the first connected account if none is set.</summary>
        private NinjaTrader.Cbi.Account GetGuardAccount()
        {
            return (!string.IsNullOrEmpty(ExpectedAccount))
                ? Account.All.FirstOrDefault(a => a.Name == ExpectedAccount)
                : Account.All.FirstOrDefault();
        }

        /// <summary>
        /// Seeds the risk-guard baselines (trailing peak for Intraday accounts, session-start
        /// equity for EOD accounts) and logs the thresholds that will block entries.
        /// </summary>
        private void InitRiskGuard()
        {
            if (AccountType == RiskAccountType.Disabled) return;
            var acct = GetGuardAccount();
            if (acct == null) { Log("[RiskGuard] WARNING: no account found for guard init"); return; }

            double netLiq = acct.Get(AccountItem.NetLiquidation, Currency.UsDollar);
            _peakNetLiq = netLiq;

            if (AccountType == RiskAccountType.EOD)
                MaybeSnapshotEodNetLiq(netLiq);

            Log(string.Format("[RiskGuard] Initialized: Type={0}  NetLiq={1:C}  StartingBalance={2:C}  MaxDrawdown={3:C}  Buffer={4:C}",
                AccountType, netLiq, AccountStartingBalance, MaxDrawdown, DrawdownSafetyBuffer));

            if (AccountType == RiskAccountType.EOD)
            {
                try
                {
                    double tmd = acct.Get(AccountItem.TrailingMaxDrawdown, Currency.UsDollar);
                    Log(string.Format("[RiskGuard]   TrailingMaxDrawdown: {0:C}  (blocks when <= {1:C} buffer)",
                        tmd, DrawdownSafetyBuffer));
                }
                catch { /* not available at init time — will be read live at signal time */ }
            }

            if (EnableProfitLock)
                Log(string.Format("[RiskGuard]   ProfitLock enabled: block entries when NetLiq >= {0:C}",
                    AccountStartingBalance + ProfitTarget));
            if (AccountType == RiskAccountType.EOD && DailyLossLimit > 0)
                Log(string.Format("[RiskGuard]   DLL guard: block entries when session loss >= {0:C}",
                    DailyLossLimit));
        }

        /// <summary>Advances the risk-guard baselines on each bar: a new equity peak, or a new trading session.</summary>
        private void UpdateRiskGuardState()
        {
            var acct = GetGuardAccount();
            if (acct == null) return;
            double netLiq = acct.Get(AccountItem.NetLiquidation, Currency.UsDollar);

            if (AccountType == RiskAccountType.Intraday)
            {
                if (netLiq > _peakNetLiq)
                    _peakNetLiq = netLiq;
            }
            else if (AccountType == RiskAccountType.EOD)
            {
                MaybeSnapshotEodNetLiq(netLiq);
            }
        }

        /// <summary>
        /// Records net liquidation once per futures session (18:00 ET to 17:00 ET next day). The
        /// daily-loss check measures against this snapshot, not against midnight. The snapshot is
        /// held in memory: enabling the strategy mid-session takes it at that moment.
        /// </summary>
        private void MaybeSnapshotEodNetLiq(double netLiq)
        {
            // Futures session: 6:00 PM ET → 5:00 PM ET next day.
            // Session date = calendar date the 6 PM open belongs to.
            DateTime etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
            DateTime sessionDate = etNow.TimeOfDay >= TimeSpan.FromHours(18)
                ? etNow.Date
                : etNow.Date.AddDays(-1);
            if (sessionDate == _eodSessionDate) return;

            _eodSessionDate  = sessionDate;
            _eodStartNetLiq  = netLiq;
            Log(string.Format("[RiskGuard] EOD session snapshot ({0:yyyy-MM-dd}): NetLiq={1:C}",
                sessionDate, netLiq));
        }

        /// <summary>
        /// Account-level gate applied before every entry. Returns null when the trade may proceed,
        /// otherwise a human-readable reason. Blocks on: profit target reached (profit lock),
        /// trailing drawdown too close, or (EOD accounts only) daily loss limit too close.
        /// </summary>
        /// <param name="maxTradeLoss">Loss to assume for the proposed trade; the caller passes the
        /// configured per-trade risk ceiling. Subtracted first, so the guard answers "would losing
        /// this trade breach a limit", not "have we already".</param>
        private string CheckRiskGuard(double maxTradeLoss = 0)
        {
            if (AccountType == RiskAccountType.Disabled) return null;
            var acct = GetGuardAccount();
            if (acct == null) return null;

            double netLiq = acct.Get(AccountItem.NetLiquidation, Currency.UsDollar);

            // Profit lock — block new entries once account reaches profit target
            if (EnableProfitLock && ProfitTarget > 0)
            {
                double lockLevel = AccountStartingBalance + ProfitTarget;
                if (netLiq >= lockLevel)
                    return string.Format("PROFIT LOCK -- NetLiq {0:C} >= target {1:C} (starting {2:C} + {3:C})",
                        netLiq, lockLevel, AccountStartingBalance, ProfitTarget);
            }

            if (AccountType == RiskAccountType.Intraday)
            {
                // The platform's AccountItem.TrailingMaxDrawdown is not usable for intraday-trailing
                // accounts (it reports a static floor where the broker trails continuously), so the
                // peak is tracked here. This is an approximation: the peak is only sampled at bar
                // close while the strategy runs.
                if (_peakNetLiq > 0)
                {
                    double threshold = _peakNetLiq - MaxDrawdown + DrawdownSafetyBuffer;
                    if (netLiq - maxTradeLoss <= threshold)
                        return string.Format(
                            "INTRADAY DRAWDOWN -- NetLiq {0:C} (- {1:C} projected) <= threshold {2:C} (peak {3:C} - {4:C} DD + {5:C} buffer)",
                            netLiq, maxTradeLoss, threshold, _peakNetLiq, MaxDrawdown, DrawdownSafetyBuffer);
                }
            }
            else if (AccountType == RiskAccountType.EOD)
            {
                // For EOD accounts the platform's AccountItem.TrailingMaxDrawdown matches the broker's
                // reported distance to drawdown, so it is used directly. Block when the remaining
                // distance (minus the projected trade loss) is within the safety buffer.
                double tmd;
                try { tmd = acct.Get(AccountItem.TrailingMaxDrawdown, Currency.UsDollar); }
                catch (Exception ex)
                {
                    Log("[RiskGuard] WARNING: could not read TrailingMaxDrawdown -- allowing entry: " + ex.Message);
                    return null;
                }
                if (tmd - maxTradeLoss <= DrawdownSafetyBuffer)
                    return string.Format(
                        "EOD DRAWDOWN -- TrailingMaxDrawdown {0:C} (- {1:C} projected) <= buffer {2:C} (floor too close)",
                        tmd, maxTradeLoss, DrawdownSafetyBuffer);

                if (DailyLossLimit > 0)
                {
                    double dllThreshold = _eodStartNetLiq - DailyLossLimit + DrawdownSafetyBuffer;
                    if (netLiq - maxTradeLoss <= dllThreshold)
                        return string.Format(
                            "EOD DLL -- NetLiq {0:C} (- {1:C} projected) <= DLL threshold {2:C} (session start {3:C} - {4:C} DLL + {5:C} buffer)",
                            netLiq, maxTradeLoss, dllThreshold, _eodStartNetLiq, DailyLossLimit, DrawdownSafetyBuffer);
                }
            }

            return null;
        }

        /// <summary>
        /// Optional gate on the trend label carried in the payload. Auto and Semi instances read
        /// separate flags so the same signal stream can be traded under two policies and compared.
        /// Returns null to allow, or the reason for blocking.
        /// </summary>
        private string CheckTrendFilter(BridgeAlertPayload payload)
        {
            bool isAuto = _tradeModeOverride ?? (TradeMode == TradeModeType.Auto);
            bool blockRanging      = isAuto ? AutoBlockEntrySignalsWhenTrendRanging      : SemiBlockEntrySignalsWhenTrendRanging;
            bool blockWeakTrend    = isAuto ? AutoBlockWeakTrend    : SemiBlockWeakTrend;
            bool blockCounterTrend = isAuto ? AutoBlockCounterTrend : SemiBlockCounterTrend;

            if (!blockRanging && !blockWeakTrend && !blockCounterTrend) return null;

            string trend = payload.Trend ?? "";
            string side  = (payload.Side ?? "BUY").ToUpper();
            string mode  = isAuto ? "Auto" : "Semi";

            if (blockRanging && trend == "Ranging")
                return string.Format("[{0}] BlockRanging=true  Trend={1}", mode, trend);

            if (blockWeakTrend && (trend == "Weak Bullish" || trend == "Weak Bearish"))
                return string.Format("[{0}] BlockWeakTrend=true  Trend={1}", mode, trend);

            if (blockCounterTrend)
            {
                bool trendUp   = trend == "Strong Bullish" || trend == "Weak Bullish";
                bool trendDown = trend == "Strong Bearish" || trend == "Weak Bearish";
                if (side == "BUY"  && trendDown)
                    return string.Format("[{0}] BlockCounterTrend=true  BUY in {1}", mode, trend);
                if (side == "SELL" && trendUp)
                    return string.Format("[{0}] BlockCounterTrend=true  SELL in {1}", mode, trend);
            }

            return null;
        }

        /// <summary>
        /// Time-of-day gate for signal sources that do not filter sessions themselves. Sources
        /// that do set <c>sessionFiltered</c> in the payload and bypass it. Times are US Eastern.
        /// Returns null to allow, or the reason for blocking.
        /// </summary>
        private string CheckSessionFilter(BridgeAlertPayload payload)
        {
            if (IgnoreSessionFilters)    return null;
            if (payload.SessionFiltered) return null;  // Pine indicator already applied session gating
            string sym = (payload.Symbol ?? "").ToUpper();
            DateTime etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, EasternZone);
            TimeSpan t = etNow.TimeOfDay;

            // Only these micro contracts have session windows; any other symbol is not filtered here.
            bool isEquity = sym == "MNQ" || sym == "MES" || sym == "MYM" || sym == "M2K";
            bool isOil    = sym == "MCL";

            if (isEquity)
            {
                bool allowed =
                    (EquityAsia        && BridgeTradeMath.IsWithinWindow(t, EquityAsiaStart,        EquityAsiaEnd))        ||
                    (EquityLondonNY    && BridgeTradeMath.IsWithinWindow(t, EquityLondonNYStart,    EquityLondonNYEnd))    ||
                    (EquityNYAfternoon && BridgeTradeMath.IsWithinWindow(t, EquityNYAfternoonStart, EquityNYAfternoonEnd));
                if (!allowed)
                    return string.Format("{0} outside allowed windows at {1:HH:mm} ET", sym, etNow);
            }
            else if (isOil)
            {
                // Oil window times are fixed (not configurable); they mirror the comments on the Oil* fields.
                bool allowed =
                    (OilLondon      && BridgeTradeMath.IsWithinWindow(t, new TimeSpan(3,  0, 0), new TimeSpan(5,  0, 0))) ||
                    (OilNYMorning   && BridgeTradeMath.IsWithinWindow(t, new TimeSpan(6,  0, 0), new TimeSpan(11, 30, 0))) ||
                    (OilNYAfternoon && BridgeTradeMath.IsWithinWindow(t, new TimeSpan(13, 0, 0), new TimeSpan(16, 0, 0)));
                if (!allowed)
                    return string.Format("{0} outside allowed windows at {1:HH:mm} ET", sym, etNow);
            }

            return null;
        }
    }
}
