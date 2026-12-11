//
// WebhookBridge.Signals.cs — from raw webhook body to a decision to trade.
//
// HandleSignal is the single entry point for payloads routed to this instance by BridgeRouter.
//

using System;
using System.Text;
using System.Windows.Media;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.DrawingTools;
using NinjaTrader.NinjaScript.AddOns;

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class WebhookBridge
    {
        /// <summary>
        /// Called by <see cref="BridgeRouter"/> once this instance is subscribed. Logs the start-up
        /// banner and account figures, initialises the risk guard and purges old log files.
        /// </summary>
        internal void OnRegistered()
        {
            var accountNames = new StringBuilder();
            foreach (var acct in Account.All)
                accountNames.Append(acct.Name).Append("  ");
            Log(string.Format("[WebhookBridge] Registered with router  TradeMode={0}  Instrument={1}  Account={2}",
                TradeMode, InstrumentRoot, ExpectedAccount));
            Log(string.Format("[WebhookBridge] Connected accounts: {0}", accountNames.ToString().Trim()));
            if (string.IsNullOrEmpty(ExpectedAccount))
                Log("[WebhookBridge] WARNING: no account selected on the strategy; the first connected account will be used for the risk guard.");
            if (AutoBlockEntrySignalsWhenTrendRanging || AutoBlockWeakTrend || AutoBlockCounterTrend ||
                SemiBlockEntrySignalsWhenTrendRanging || SemiBlockWeakTrend || SemiBlockCounterTrend)
            {
                Log(string.Format("[TrendFilter] Auto -- BlockRanging={0}  BlockWeakTrend={1}  BlockCounterTrend={2}",
                    AutoBlockEntrySignalsWhenTrendRanging, AutoBlockWeakTrend, AutoBlockCounterTrend));
                Log(string.Format("[TrendFilter] Semi -- BlockRanging={0}  BlockWeakTrend={1}  BlockCounterTrend={2}",
                    SemiBlockEntrySignalsWhenTrendRanging, SemiBlockWeakTrend, SemiBlockCounterTrend));
            }
            LogAccountStatus();
            InitRiskGuard();
            PurgeOldLogs();
        }

        /// <summary>
        /// Entry point for every webhook routed to this instance. Runs on a thread-pool thread
        /// owned by <see cref="BridgeRouter"/>, so anything touching NinjaTrader UI or order
        /// submission is marshalled to the chart dispatcher at the end.
        /// </summary>
        /// <remarks>
        /// Pipeline: parse, source filter, shared-secret check, command and annotation payloads,
        /// then for entries a chain of gates (cross-instance entry claim, armed, risk guard,
        /// session, trend, minimum stop distance, no trade already active). Each gate in this method
        /// that rejects releases the entry claim first. A Semi instance shows the confirmation
        /// dialog even when the risk guard objects, so the operator sees why; an Auto instance
        /// simply drops the signal.
        /// </remarks>
        internal void HandleSignal(string body)
        {
            try
            {
                BridgeAlertPayload payload;
                try   { payload = BridgeAlertPayload.Parse(body); }
                catch (Exception ex)
                {
                    Log(string.Format("[WebhookBridge] JSON parse error: {0}", ex.Message));
                    return;
                }

                // Source filter — every instance must declare its source; unconfigured instances are blocked
                if (string.IsNullOrEmpty(SignalSource))
                {
                    Log("[WebhookBridge][ERROR] SignalSource not configured — signal blocked. Set Signal Source in strategy properties.");
                    return;
                }
                if (payload.Source != SignalSource)
                    return;

                // The raw body carries the shared secret; mask it so it never reaches the log file.
                Log(string.Format("[WebhookBridge] Received: {0}", BridgeAlertPayload.MaskSecrets(body)));

                // An empty WebhookSecret disables this check. Set one in the config file for any
                // deployment reachable from outside. Compared in constant time.
                if (!string.IsNullOrEmpty(WebhookSecret) && !BridgeAlertPayload.SecretMatches(payload.Secret, WebhookSecret))
                {
                    Log("[WebhookBridge] REJECTED — invalid webhook secret");
                    return;
                }

                // ── Test and runtime-command payloads ─────────────────────────
                if (payload.Type == "test")
                {
                    Log("[WebhookBridge] TEST payload received and ignored.");
                    return;
                }

                if (payload.Type == "cmd")
                {
                    switch (payload.Cmd)
                    {
                        case "arm":
                            _armed = true;
                            Log("[WebhookBridge] ARMED — entries enabled");
                            break;
                        case "disarm":
                            _armed = false;
                            Log("[WebhookBridge] DISARMED — entries blocked");
                            break;
                        case "mode":
                            _tradeModeOverride = (payload.Value == "auto");
                            Log("[WebhookBridge] TradeMode set to " + payload.Value + " (runtime override)");
                            break;
                    }
                    return;
                }

                // ── POI alerts: draw/remove level, no order placement ─────────
                if (payload.Type == "poi")
                {
                    Log(string.Format("[WebhookBridge] POI received: {0} {1} @ {2}  Trend={3}",
                        payload.Direction, payload.Symbol, payload.Poi, payload.Trend));
                    double poiPrice  = payload.Poi;
                    bool   poiUp     = (payload.Direction ?? "BUY").ToUpper() == "BUY";
                    string trendText = payload.Trend ?? "";
                    _poiPrice = poiPrice;
                    _poiUp    = poiUp;
                    _poiTrend = trendText;
                    SaveState();
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        // A new level starts a new setup: clear the previous trade's entry arrow,
                        // stop line and single-target line.
                        RemoveDrawObject("LG_Entry");
                        RemoveDrawObject("LG_Entry_TP");
                        RemoveDrawObject("LG_Entry_SL");

                        Brush poiBrush = poiUp ? Brushes.Fuchsia : new SolidColorBrush(Color.FromRgb(0xed, 0x70, 0x10));
                        Draw.HorizontalLine(this, "LG_POI", poiPrice, poiBrush);

                        Brush trendBrush;
                        switch (trendText)
                        {
                            case "Strong Bullish": trendBrush = Brushes.Lime;           break;
                            case "Weak Bullish":   trendBrush = Brushes.MediumSeaGreen; break;
                            case "Ranging":        trendBrush = Brushes.Yellow;         break;
                            case "Weak Bearish":   trendBrush = Brushes.Orange;         break;
                            case "Strong Bearish": trendBrush = Brushes.Red;            break;
                            default:               trendBrush = Brushes.Gray;           break;
                        }
                        Draw.TextFixed(this, "LG_Trend",
                            "Trend: " + trendText, TextPosition.TopLeft,
                            trendBrush, new Gui.Tools.SimpleFont("Consolas", 14),
                            Brushes.Transparent, Brushes.Transparent, 0);

                        Log(string.Format("[WebhookBridge] POI line drawn @ {0}  Trend={1}", poiPrice, trendText));
                    }));
                    return;
                }

                if (payload.Type == "poi_expired")
                {
                    Log(string.Format("[WebhookBridge] POI expired: {0}", payload.Symbol));
                    _poiPrice = 0;
                    _poiTrend = "";
                    SaveState();
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        RemoveDrawObject("LG_POI");
                        RemoveDrawObject("LG_Trend");
                        Log("[WebhookBridge] POI line removed.");
                    }));
                    return;
                }

                // ── Entry alert ───────────────────────────────────────────────
                // Cross-instance duplicate guard: block if another bridge on this account is already
                // processing an entry for this instrument (covers the gap before position appears).
                if (!BridgeRouter.TryClaimEntry(InstrumentRoot, ExpectedAccount))
                {
                    Log("[WebhookBridge] BLOCKED — entry already in progress for this instrument+account");
                    return;
                }

                var signal = BuildTradeSignal(payload);
                if (signal == null)
                {
                    BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                    return;
                }

                // Contrarian mode: take the other side of the signal. Stop and target are mirrored
                // around the entry price so the distances are preserved.
                if (ContrarianMode)
                {
                    signal.Side = signal.Side == "BUY" ? "SELL" : "BUY";
                    signal.Sl   = 2 * signal.Entry - signal.Sl;
                    signal.Tp   = 2 * signal.Entry - signal.Tp;
                    Log(string.Format("[ContrarianMode] Flipped to {0}  Entry={1:F4}  SL={2:F4}  TP={3:F4}",
                        signal.Side, signal.Entry, signal.Sl, signal.Tp));
                }

                // An entry payload may carry its point-of-interest level as well; draw it so the
                // level shows even when no separate "poi" alert arrived. The colour follows the
                // payload's original side, before any contrarian flip.
                if (payload.Poi > 0)
                {
                    bool   entryPoiUp    = (payload.Side ?? "BUY").ToUpper() == "BUY";
                    double entryPoiPrice = payload.Poi;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        Brush poiBrush = entryPoiUp ? Brushes.Fuchsia : new SolidColorBrush(Color.FromRgb(0xed, 0x70, 0x10));
                        Draw.HorizontalLine(this, "LG_POI", entryPoiPrice, poiBrush);
                    }));
                }

                if (!_armed)
                {
                    Log("[WebhookBridge] DISARMED -- entry signal ignored");
                    BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                    return;
                }

                string guardBlock = CheckRiskGuard(MaxDollarRisk);
                bool autoEx = _tradeModeOverride ?? (TradeMode == TradeModeType.Auto);

                if (guardBlock != null)
                {
                    Log("[RiskGuard] BLOCKED -- " + guardBlock);
                    if (autoEx)
                    {
                        BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                        return;
                    }
                }

                string sessionBlock = CheckSessionFilter(payload);
                if (sessionBlock != null)
                {
                    Log("[SessionFilter] BLOCKED -- " + sessionBlock);
                    BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                    return;
                }

                string trendBlock = CheckTrendFilter(payload);
                if (trendBlock != null)
                {
                    Log("[TrendFilter] BLOCKED -- " + trendBlock);
                    BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                    return;
                }

                int slTicksCheck = (int)Math.Round(Math.Abs(signal.Entry - signal.Sl) / TickSize);
                if (slTicksCheck < MinSlTicks)
                {
                    Log(string.Format("[WebhookBridge] ORDER BLOCKED -- SL too tight: {0} ticks (min {1})", slTicksCheck, MinSlTicks));
                    BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                    return;
                }

                if (_autoShot != null)
                {
                    Log("[WebhookBridge/AutoOCO][BLOCKED_ACTIVE] Trade rejected — auto shot still active on this instance.");
                    BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                    return;
                }
                if (_autoRecoveryBlocked)
                {
                    Log("[WebhookBridge/AutoOCO][BLOCKED_RECOVERY] Trade rejected — recovery error requires manual reset.");
                    BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                    return;
                }

                // Entry gate held — released in ResetAutoShot when trade completes
                if (autoEx)
                    Dispatcher.BeginInvoke(new Action(() => PlaceAutoOrder(signal)));
                else
                    Dispatcher.BeginInvoke(new Action(() => ShowConfirmDialog(signal, guardBlock)));
            }
            catch (Exception ex)
            {
                Log(string.Format("[WebhookBridge] HandleSignal error: {0}", ex.Message));
                BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
            }
        }

        // ── Signal Building ───────────────────────────────────────────────────────

        /// <summary>
        /// Turns a parsed payload into a fully resolved trade: platform instrument, stop and
        /// target prices (from the payload, or derived from ATR when the payload has none),
        /// quantity sized from dollar risk, and the risk/reward figures shown in the dialog.
        /// Returns null when the symbol is not mapped.
        /// </summary>
        private BridgeTradeSignal BuildTradeSignal(BridgeAlertPayload p)
        {
            string ntInstrument;
            if (!BridgeInstrumentMap.TryGetNtInstrument(p.Symbol, out ntInstrument))
            {
                Log(string.Format("[WebhookBridge] No instrument mapping for symbol: '{0}'", p.Symbol));
                return null;
            }

            double tickSize   = BridgeInstrumentMap.GetTickSize(p.Symbol);
            double pointValue = p.PointValue > 0
                ? p.PointValue
                : BridgeInstrumentMap.GetPointValue(p.Symbol);  // some sources cannot send pointvalue

            string side = (p.Side ?? "BUY").ToUpper();
            bool   isBuy = side == "BUY";

            // ATR fallback: when sl=0 or tp=0 (a source that cannot supply price levels),
            // compute SL/TP from the last captured bar's ATR.
            double sl = p.Sl;
            double tp = p.Tp;
            if ((sl == 0 || tp == 0) && _currentAtr > 0)
            {
                double slDist = _currentAtr * _atrFallbackSlMult;
                double tpDist = _currentAtr * _atrFallbackTpMult;
                sl = isBuy ? p.Entry - slDist : p.Entry + slDist;
                tp = isBuy ? p.Entry + tpDist : p.Entry - tpDist;
                Log(string.Format("[WebhookBridge] ATR fallback SL/TP: ATR={0:F4}  SL={1:F4}  TP={2:F4}",
                    _currentAtr, sl, tp));
            }

            double slPoints = Math.Abs(p.Entry - sl);
            double tpPoints = Math.Abs(tp       - p.Entry);
            double rr       = p.Rr > 0 ? p.Rr : (slPoints > 0 ? tpPoints / slPoints : 0);

            // Positive payload qty is an explicit contract count. qty=0 lets the bridge size from risk.
            double effectiveMaxRisk = (p.TestMaxRisk > 0) ? p.TestMaxRisk : MaxDollarRisk;
            int qty = BridgeTradeMath.ComputeQuantity(p.Qty, slPoints, pointValue, effectiveMaxRisk, MaxContracts);

            return new BridgeTradeSignal
            {
                NtInstrument = ntInstrument,
                AccountName  = !string.IsNullOrEmpty(ExpectedAccount) ? ExpectedAccount : "(chart active account)",
                Side         = side,
                Entry        = p.Entry,
                Sl           = sl,
                Tp           = tp,
                Poi          = p.Poi,
                Qty          = qty,
                Rr           = rr,
                TickSize     = tickSize,
                PointValue   = pointValue,
                SlPoints     = slPoints,
                TpPoints     = tpPoints,
                SlTicks      = tickSize > 0 ? (int)Math.Round(slPoints / tickSize) : 0,
                TpTicks      = tickSize > 0 ? (int)Math.Round(tpPoints / tickSize) : 0,
                DollarRisk   = slPoints * pointValue * qty,
                DollarReward = tpPoints * pointValue * qty,
                Source       = p.Source ?? "Unknown",
                UsePayloadExitPrices = p.Sl > 0 && p.Tp > 0
            };
        }

        // ── Dialog ────────────────────────────────────────────────────────────────

        /// <summary>Semi mode: show the trade for approval on the UI thread, then place it or release the entry claim.</summary>
        /// <remarks>
        /// Both submit buttons place the same order: whether the trade is scaled out is decided by
        /// its size (MinQtyForScaleOut), not by the button. The button pressed is only logged.
        /// </remarks>
        private void ShowConfirmDialog(BridgeTradeSignal signal, string warningReason = null)
        {
            LogSignal(signal);

            ConfirmDialogResult dialogResult = BridgeConfirmDialog.Show(signal, warningReason);

            if (dialogResult == ConfirmDialogResult.SingleTp || dialogResult == ConfirmDialogResult.ScaleOut)
            {
                string btn = dialogResult == ConfirmDialogResult.SingleTp ? "1 TP" : "Scale Out";
                Log(string.Format("[WebhookBridge] User selected {0} — placing AutoOCO.", btn));
                PlaceAutoOrder(signal);
            }
            else
            {
                Log(string.Format("[WebhookBridge] User cancelled: {0} {1}", signal.Side, signal.NtInstrument));
                BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
            }
        }

        /// <summary>Logs the resolved trade in the same shape the confirmation dialog displays it.</summary>
        private void LogSignal(BridgeTradeSignal signal)
        {
            Log(string.Format("[WebhookBridge] Signal: {0} {1}x {2}",
                signal.Side, signal.Qty, signal.NtInstrument));
            Log(string.Format("[WebhookBridge]   Entry={0:N4}  SL={1:N4} ({2} ticks)  TP={3:N4} ({4} ticks)",
                signal.Entry, signal.Sl, signal.SlTicks, signal.Tp, signal.TpTicks));
            Log(string.Format("[WebhookBridge]   $Risk={0:N0}  $Reward={1:N0}  R:R=1:{2:F2}",
                signal.DollarRisk, signal.DollarReward, signal.Rr));
        }
    }
}
