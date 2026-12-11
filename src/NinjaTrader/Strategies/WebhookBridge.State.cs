//
// WebhookBridge.State.cs — state persistence and restart recovery.
//
// A strategy that holds its trade only in memory orphans live orders when the platform
// restarts. The bridge therefore writes the whole trade to disk when it is planned and at
// every fill, stop move and error and, on start-up, rebuilds it and re-attaches to the
// orders still working at the broker.
// When the two cannot be reconciled it stops and asks for a human; it never guesses.
//

using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.DrawingTools;

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class WebhookBridge
    {
        /// <summary>
        /// Persists the chart annotation state and the complete AutoOCO trade (every leg, its
        /// prices, order names, fill counts and state) to a small key=value file. Called when a
        /// trade is planned, at every fill, stop move and error, and when the trade is cleared,
        /// so a platform restart mid-trade can be recovered from.
        /// </summary>
        private void SaveState()
        {
            try
            {
                var lines = new List<string>();
                // Layout version. RestoreAutoShotFromState ignores a file written under any other
                // version, so bump this whenever keys change.
                lines.Add("state_schema=2");
                if (_poiPrice > 0)
                {
                    lines.Add("poi_price=" + _poiPrice.ToString("F4"));
                    lines.Add("poi_up="    + (_poiUp ? "true" : "false"));
                    lines.Add("poi_trend=" + _poiTrend);
                }
                if (_autoShot != null)
                {
                    lines.Add("auto_is_buy="           + (_autoShot.IsBuy ? "true" : "false"));
                    lines.Add("auto_side="             + _autoShot.Side);
                    lines.Add("auto_source="           + (_autoShot.Source ?? ""));
                    lines.Add("auto_nt_instrument="    + (_autoShot.NtInstrument ?? ""));
                    lines.Add("auto_entry_intended="   + _autoShot.EntryIntended.ToString("F4"));
                    lines.Add("auto_entry_avg="        + _autoShot.EntryAvgPrice.ToString("F4"));
                    lines.Add("auto_entry_fill_value=" + _autoShot.EntryFillValueSum.ToString("F4"));
                    lines.Add("auto_entry_filled_qty=" + _autoShot.EntryFilledQty);
                    lines.Add("auto_total_qty="        + _autoShot.TotalQty);
                    lines.Add("auto_point_value="      + _autoShot.PointValue.ToString("F4"));
                    lines.Add("auto_initial_sl="       + _autoShot.InitialSl.ToString("F4"));
                    lines.Add("auto_initial_tp="       + _autoShot.InitialTp.ToString("F4"));
                    lines.Add("auto_use_payload_exits=" + (_autoShot.UsePayloadExitPrices ? "true" : "false"));
                    lines.Add("auto_t1_handled="       + (_autoShot.T1Handled ? "true" : "false"));
                    lines.Add("auto_t2_handled="       + (_autoShot.T2Handled ? "true" : "false"));
                    lines.Add("auto_leg_count="        + _autoShot.Legs.Count);
                    foreach (var leg in _autoShot.Legs)
                    {
                        string pfx = "auto_leg" + leg.Index + "_";
                        lines.Add(pfx + "index="         + leg.Index);
                        lines.Add(pfx + "qty="           + leg.Qty);
                        lines.Add(pfx + "tp_price="      + leg.TpPrice.ToString("F4"));
                        lines.Add(pfx + "initial_stop="  + leg.InitialStopPrice.ToString("F4"));
                        lines.Add(pfx + "stop_price="    + leg.StopPrice.ToString("F4"));
                        lines.Add(pfx + "oco_id="        + leg.OcoId);
                        lines.Add(pfx + "tp_name="       + leg.TpOrderName);
                        lines.Add(pfx + "stop_name="     + leg.StopOrderName);
                        lines.Add(pfx + "target_filled=" + leg.TargetFilledQty);
                        lines.Add(pfx + "stop_filled="   + leg.StopFilledQty);
                        lines.Add(pfx + "state="         + leg.State.ToString());
                    }
                }
                File.WriteAllLines(StateFilePath, lines);
            }
            catch (Exception ex) { Log("[WebhookBridge] SaveState: " + ex.Message); }
        }

        /// <summary>Restores chart annotations (level line and trend label) after a chart reload or restart.</summary>
        private void RedrawFromState()
        {
            try
            {
                // Always clear the entry arrow, stop line and single-target line left by a previous
                // session (restart mid-trade, manual close, platform restart) before redrawing from
                // state. The per-leg target lines (LG_Entry_T1..T3) are cleared at the next entry fill.
                RemoveDrawObject("LG_Entry");
                RemoveDrawObject("LG_Entry_TP");
                RemoveDrawObject("LG_Entry_SL");

                if (!File.Exists(StateFilePath))
                {
                    // No state file means bridge wasn't running when the last poi/entry fired.
                    // Remove any stale workspace drawings from a previous session.
                    RemoveDrawObject("LG_POI");
                    RemoveDrawObject("LG_Trend");
                    Log("[WebhookBridge] No state file — stale drawings cleared");
                    return;
                }
                var dict = new Dictionary<string, string>();
                foreach (var line in File.ReadAllLines(StateFilePath))
                {
                    int idx = line.IndexOf('=');
                    if (idx > 0) dict[line.Substring(0, idx)] = line.Substring(idx + 1);
                }

                if (dict.ContainsKey("poi_price"))
                {
                    double poiPrice = double.Parse(dict["poi_price"]);
                    bool   poiUp    = dict.ContainsKey("poi_up") && dict["poi_up"] == "true";
                    string trend    = dict.ContainsKey("poi_trend") ? dict["poi_trend"] : "";
                    _poiPrice = poiPrice; _poiUp = poiUp; _poiTrend = trend;

                    Brush poiBrush = poiUp ? Brushes.Fuchsia : new SolidColorBrush(Color.FromRgb(0xed, 0x70, 0x10));
                    Draw.HorizontalLine(this, "LG_POI", poiPrice, poiBrush);

                    if (!string.IsNullOrEmpty(trend))
                    {
                        Brush trendBrush;
                        switch (trend)
                        {
                            case "Strong Bullish": trendBrush = Brushes.Lime;           break;
                            case "Weak Bullish":   trendBrush = Brushes.MediumSeaGreen; break;
                            case "Ranging":        trendBrush = Brushes.Yellow;         break;
                            case "Weak Bearish":   trendBrush = Brushes.Orange;         break;
                            case "Strong Bearish": trendBrush = Brushes.Red;            break;
                            default:               trendBrush = Brushes.Gray;           break;
                        }
                        Draw.TextFixed(this, "LG_Trend",
                            "Trend: " + trend, TextPosition.TopLeft,
                            trendBrush, new Gui.Tools.SimpleFont("Consolas", 14),
                            Brushes.Transparent, Brushes.Transparent, 0);
                    }
                }

                Log("[WebhookBridge] State restored from " + StateFilePath);
            }
            catch (Exception ex) { Log("[WebhookBridge] RedrawFromState: " + ex.Message); }
        }

        /// <summary>
        /// Step 1 of restart recovery: rebuild the in-memory trade from the state file. Order
        /// object references cannot be persisted, so this restores only the description of the
        /// trade; <see cref="RecoverAutoShot"/> re-attaches the live orders.
        /// </summary>
        private void RestoreAutoShotFromState()
        {
            try
            {
                if (!File.Exists(StateFilePath)) return;
                var dict = new Dictionary<string, string>();
                foreach (var line in File.ReadAllLines(StateFilePath))
                {
                    int idx = line.IndexOf('=');
                    if (idx > 0) dict[line.Substring(0, idx)] = line.Substring(idx + 1);
                }
                if (!dict.ContainsKey("state_schema") || dict["state_schema"] != "2") return;
                if (!dict.ContainsKey("auto_total_qty")) return;

                int legCount = dict.ContainsKey("auto_leg_count") ? int.Parse(dict["auto_leg_count"]) : 0;
                var shot = new AutoShot
                {
                    IsBuy             = dict.ContainsKey("auto_is_buy")            && dict["auto_is_buy"] == "true",
                    Side              = dict.ContainsKey("auto_side")              ? dict["auto_side"]                            : "BUY",
                    Source            = dict.ContainsKey("auto_source")            ? dict["auto_source"]                          : SignalSource,
                    NtInstrument      = dict.ContainsKey("auto_nt_instrument")     ? dict["auto_nt_instrument"]                   : InstrumentRoot,
                    EntryIntended     = dict.ContainsKey("auto_entry_intended")    ? double.Parse(dict["auto_entry_intended"])    : 0,
                    EntryAvgPrice     = dict.ContainsKey("auto_entry_avg")         ? double.Parse(dict["auto_entry_avg"])         : 0,
                    EntryFillValueSum = dict.ContainsKey("auto_entry_fill_value")  ? double.Parse(dict["auto_entry_fill_value"])  : 0,
                    EntryFilledQty    = dict.ContainsKey("auto_entry_filled_qty")  ? int.Parse(dict["auto_entry_filled_qty"])     : 0,
                    TotalQty          = int.Parse(dict["auto_total_qty"]),
                    PointValue        = dict.ContainsKey("auto_point_value")       ? double.Parse(dict["auto_point_value"])       : 0,
                    InitialSl         = dict.ContainsKey("auto_initial_sl")        ? double.Parse(dict["auto_initial_sl"])        : 0,
                    InitialTp         = dict.ContainsKey("auto_initial_tp")        ? double.Parse(dict["auto_initial_tp"])        : 0,
                    UsePayloadExitPrices = dict.ContainsKey("auto_use_payload_exits") && dict["auto_use_payload_exits"] == "true",
                    T1Handled         = dict.ContainsKey("auto_t1_handled")        && dict["auto_t1_handled"] == "true",
                    T2Handled         = dict.ContainsKey("auto_t2_handled")        && dict["auto_t2_handled"] == "true",
                    Legs              = new List<AutoLeg>()
                };
                for (int i = 0; i < legCount; i++)
                {
                    string pfx = "auto_leg" + i + "_";
                    if (!dict.ContainsKey(pfx + "state")) continue;
                    AutoLegState legState;
                    if (!Enum.TryParse(dict[pfx + "state"], out legState)) continue;
                    shot.Legs.Add(new AutoLeg
                    {
                        Index            = i,
                        Qty              = dict.ContainsKey(pfx + "qty")           ? int.Parse(dict[pfx + "qty"])              : 0,
                        TpPrice          = dict.ContainsKey(pfx + "tp_price")      ? double.Parse(dict[pfx + "tp_price"])      : 0,
                        InitialStopPrice = dict.ContainsKey(pfx + "initial_stop")  ? double.Parse(dict[pfx + "initial_stop"])  : 0,
                        StopPrice        = dict.ContainsKey(pfx + "stop_price")    ? double.Parse(dict[pfx + "stop_price"])    : 0,
                        OcoId            = dict.ContainsKey(pfx + "oco_id")        ? dict[pfx + "oco_id"]                      : "",
                        TpOrderName      = dict.ContainsKey(pfx + "tp_name")       ? dict[pfx + "tp_name"]                     : "",
                        StopOrderName    = dict.ContainsKey(pfx + "stop_name")     ? dict[pfx + "stop_name"]                   : "",
                        TargetFilledQty  = dict.ContainsKey(pfx + "target_filled") ? int.Parse(dict[pfx + "target_filled"])    : 0,
                        StopFilledQty    = dict.ContainsKey(pfx + "stop_filled")   ? int.Parse(dict[pfx + "stop_filled"])      : 0,
                        State            = legState
                    });
                }
                _autoShot            = shot;
                _pendingAutoRecovery = true;
            }
            catch (Exception ex) { Log("[WebhookBridge/AutoOCO][RECOVERY] RestoreAutoShotFromState: " + ex.Message); }
        }

        /// <summary>
        /// Step 2 of restart recovery: reconcile the restored trade against the orders actually
        /// working at the broker, matching by the deterministic per-leg order names.
        /// </summary>
        /// <remarks>
        /// Outcomes, in order of preference: every open leg found and re-attached (management
        /// resumes); nothing found and the position is flat (trade is over, clear it); anything
        /// in between (block new entries and ask for manual review). The bridge never guesses
        /// when a position might be partly unprotected.
        /// </remarks>
        private void RecoverAutoShot()
        {
            if (_autoShot == null) return;

            if (_autoShot.EntryFilledQty < _autoShot.TotalQty)
            {
                if (_autoShot.EntryFilledQty == 0)
                {
                    Log(string.Format("[WebhookBridge/AutoOCO][RECOVERY][NO_FILL] Entry 0/{0} filled at restart and no risk is active. Clearing auto shot.",
                        _autoShot.TotalQty));
                    ResetAutoShot();
                    return;
                }

                Log(string.Format("[WebhookBridge/AutoOCO][RECOVERY][PARTIAL_ENTRY] Entry incomplete at restart ({0}/{1} filled). All legs set to Error. Flatten manually and reset.",
                    _autoShot.EntryFilledQty, _autoShot.TotalQty));
                foreach (var leg in _autoShot.Legs)
                    leg.State = AutoLegState.Error;
                _autoRecoveryBlocked = true;
                SaveState();
                return;
            }

            // Key by name: order names are deterministic, built from the instance (account) tag and the leg index.
            var live = new Dictionary<string, Order>(StringComparer.Ordinal);
            foreach (Order o in Account.Orders)
                if (o.OrderState == OrderState.Working || o.OrderState == OrderState.Accepted)
                    live[o.Name] = o;

            int reattached = 0, errors = 0, closed = 0, movePendingRecovered = 0;
            foreach (var leg in _autoShot.Legs)
            {
                if (leg.State == AutoLegState.ClosedByTarget || leg.State == AutoLegState.ClosedByStop)
                { closed++; continue; }

                Order tpRef = live.ContainsKey(leg.TpOrderName)  ? live[leg.TpOrderName]  : null;
                Order slRef = live.ContainsKey(leg.StopOrderName) ? live[leg.StopOrderName] : null;

                if (tpRef == null || slRef == null)
                {
                    Log(string.Format("[WebhookBridge/AutoOCO][RECOVERY][ERROR] Leg {0}: {1}. Set to Error.",
                        leg.Index,
                        tpRef == null && slRef == null
                            ? "both TP '" + leg.TpOrderName + "' and SL '" + leg.StopOrderName + "' missing"
                            : tpRef == null ? "TP '" + leg.TpOrderName + "' not found"
                                           : "SL '" + leg.StopOrderName + "' not found"));
                    leg.State = AutoLegState.Error;
                    errors++;
                }
                else
                {
                    leg.TpOrder   = tpRef;
                    leg.StopOrder = slRef;
                    if (leg.State == AutoLegState.MovePending)
                    {
                        leg.State = AutoLegState.Working;
                        movePendingRecovered++;
                    }
                    reattached++;
                }
            }

            if (errors > 0)
            {
                if (reattached == 0 && !HasLivePositionForThisInstrument())
                {
                    Log(string.Format("[WebhookBridge/AutoOCO][RECOVERY][AUTO_CLEAR] All {0} legs missing, position flat. Clearing auto shot.",
                        _autoShot.Legs.Count));
                    ResetAutoShot();
                    return;
                }

                _autoRecoveryBlocked = true;
                SaveState();
            }

            if (errors == 0 && reattached > 0)
                Log("[WebhookBridge/AutoOCO][RECOVERY][OK] All legs reattached; shot active.");

            Log(string.Format("[WebhookBridge/AutoOCO][RECOVERY] Complete: reattached={0} errors={1} closed={2} movePendingRecovered={3} blocked={4}",
                reattached, errors, closed, movePendingRecovered, _autoRecoveryBlocked));
        }

        /// <summary>True when the account holds a non-flat position in this chart's instrument.</summary>
        private bool HasLivePositionForThisInstrument()
        {
            if (Account == null || Instrument == null) return false;
            string instrName = Instrument.MasterInstrument.Name.TrimStart('@');
            foreach (var pos in Account.Positions)
            {
                if (pos.Instrument != null &&
                    pos.Instrument.MasterInstrument.Name.TrimStart('@') == instrName &&
                    pos.MarketPosition != MarketPosition.Flat &&
                    pos.Quantity != 0)
                    return true;
            }
            return false;
        }
    }
}
