//
// WebhookBridge.OrderEvents.cs — NinjaTrader callbacks that drive the AutoOCO state machine.
//
// Leg lifecycle
//   PendingInitialSubmit -> Working -> ClosedByTarget | ClosedByStop
//                              \-> MovePending -> Working     (breakeven / trail stop move)
//   any state -> Error on a rejected bracket order, an overfill, or a failed restart recovery
//                (blocks new entries)
//
// OnOrderUpdate      keeps order references current and advances leg states
// OnExecutionUpdate  counts fills; submits brackets on full entry fill; triggers stop moves
// OnPositionUpdate   clears the trade whenever the position goes flat
//

using System;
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
        /// Order-state callback. Deliberately does no fill accounting (that belongs to
        /// <see cref="OnExecutionUpdate"/>, which reports partial fills exactly); it only keeps
        /// each leg's order references current and advances the leg state machine:
        /// PendingInitialSubmit to Working once both bracket orders are live, and MovePending
        /// back to Working once a replaced stop is accepted.
        /// </summary>
        /// <remarks>
        /// A rejected bracket order is treated as fatal for the trade: the leg is marked Error and
        /// new entries are blocked until a human has looked, because a position may be unprotected.
        /// </remarks>
        protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice,
            int quantity, int filled, double averageFillPrice,
            OrderState orderState, DateTime time, ErrorCode error, string comment)
        {
            if (orderState == OrderState.Rejected)
            {
                Log(string.Format("[WebhookBridge] Order rejected: {0}  error={1}", order.Name, error));
            }

            // Reference assignment and state transitions only (no fill logic here)
            if (_autoShot != null)
            {
                string entryName = "LgOCO_" + _instanceTag + "_Entry";

                if (order.Name == entryName)
                {
                    _autoShot.EntryOrder = order;   // always capture latest ref

                    // OrderState.Cancelled is NinjaTrader's API name, spelled the British way.
                    bool clearDeadEntry =
                        orderState == OrderState.Rejected ||
                        (orderState == OrderState.Cancelled && _autoShot.EntryFilledQty == 0);

                    if (clearDeadEntry)
                    {
                        string reason = orderState == OrderState.Rejected
                            ? "rejected"
                            : "canceled with no fill";
                        Log(string.Format("[WebhookBridge/AutoOCO] Entry order {0} — clearing shot.", reason));
                        _autoShot = null;
                        SaveState();
                        return;
                    }
                }
                else
                {
                    foreach (var leg in _autoShot.Legs)
                    {
                        bool isLegTp = order.Name == leg.TpOrderName;
                        bool isLegSl = order.Name == leg.StopOrderName;
                        if (!isLegTp && !isLegSl) continue;

                        if (orderState == OrderState.Working || orderState == OrderState.Accepted)
                        {
                            if (isLegTp)
                            {
                                leg.TpOrder = order;
                                if (leg.State == AutoLegState.PendingInitialSubmit && leg.StopOrder != null)
                                    leg.State = AutoLegState.Working;
                            }
                            else
                            {
                                leg.StopOrder = order;
                                if (leg.State == AutoLegState.PendingInitialSubmit && leg.TpOrder != null)
                                    leg.State = AutoLegState.Working;
                                // A stop move gives the leg a new OCO id, so only the replacement stop
                                // matches; a late update for the old stop must not end the move.
                                else if (leg.State == AutoLegState.MovePending && order.Oco == leg.OcoId)
                                    leg.State = AutoLegState.Working;
                            }
                        }
                        else if (orderState == OrderState.Cancelled && leg.State == AutoLegState.MovePending)
                        {
                            // Old order canceled during a replace cycle — clear stale ref
                            if (isLegTp && ReferenceEquals(leg.TpOrder,  order)) leg.TpOrder  = null;
                            if (isLegSl && ReferenceEquals(leg.StopOrder, order)) leg.StopOrder = null;
                        }
                        else if (orderState == OrderState.Cancelled)
                        {
                            Log(string.Format("[WebhookBridge/AutoOCO][WARN] Leg {0} {1} canceled unexpectedly (state={2}).",
                                leg.Index, isLegTp ? "TP" : "SL", leg.State));
                        }
                        else if (orderState == OrderState.Rejected)
                        {
                            Log(string.Format("[WebhookBridge/AutoOCO][ERROR] Leg {0} {1} rejected — error={2}  set to Error.",
                                leg.Index, isLegTp ? "TP" : "SL", error));
                            leg.State = AutoLegState.Error;
                            _autoRecoveryBlocked = true;
                            SaveState();
                        }
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Fill callback and the heart of the AutoOCO path.
        /// A. Entry fills accumulate until the full quantity is in; only then are the exit
        ///    brackets submitted. If the payload supplied both a stop and a target, those exact
        ///    prices are used for every leg; otherwise the stop and the per-leg targets are
        ///    re-derived from the real average fill.
        /// B. Exit fills close a leg by target or by stop and trigger the stop moves on the
        ///    remaining legs (breakeven after target 1, trail after target 2).
        /// </summary>
        /// <remarks>
        /// Every leg gets its own OCO pair with its own id. An earlier design shared one OCO id
        /// across all targets; the first target fill then canceled every other exit, and the
        /// broker rejected re-use of the id when the stop was resubmitted. See docs/design.
        /// Any exception here blocks further entries: state is no longer trustworthy.
        /// </remarks>
        protected override void OnExecutionUpdate(Execution execution, string executionId, double price, int quantity,
            MarketPosition marketPosition, string orderId, DateTime time)
        {
            if (_autoShot == null) return;

            try
            {
                string entryName = "LgOCO_" + _instanceTag + "_Entry";

                // ── A. Entry fill accumulation ──────────────────────────────────────
                if (execution.Name == entryName)
                {
                    _autoShot.EntryFillValueSum += price * quantity;
                    _autoShot.EntryFilledQty    += quantity;

                    if (_autoShot.EntryFilledQty > _autoShot.TotalQty)
                    {
                        Log(string.Format("[WebhookBridge/AutoOCO][ERROR] Entry OVERFILL: filled={0} expected={1} — blocking shot.",
                            _autoShot.EntryFilledQty, _autoShot.TotalQty));
                        foreach (var leg in _autoShot.Legs) leg.State = AutoLegState.Error;
                        _autoRecoveryBlocked = true;
                        SaveState();
                        return;
                    }

                    if (_autoShot.EntryFilledQty < _autoShot.TotalQty)
                    {
                        SaveState();
                        return;
                    }

                    // Full fill — compute avg, reset leg states, recompute TPs, submit OCO pairs
                    _autoShot.EntryAvgPrice = _autoShot.EntryFillValueSum / _autoShot.TotalQty;

                    double slDist    = Math.Abs(_autoShot.EntryIntended - _autoShot.InitialSl);
                    double[] tpRR    = new[] { Tp1RR, Tp2RR, Tp3RR };

                    // Explicit invariant: legs must be PendingInitialSubmit before submission
                    foreach (var leg in _autoShot.Legs) leg.State = AutoLegState.PendingInitialSubmit;

                    // Exit prices. If the payload supplied both sl and tp (UsePayloadExitPrices) they are
                    // used as sent: every leg shares that one target, and the R multiples and tick buffers
                    // do not apply. Otherwise the stop distance and per-leg R-multiple targets are
                    // re-anchored to the actual average fill, because the signal's entry is the
                    // TradingView bar close and the fill can differ.
                    double recomputedStop = _autoShot.UsePayloadExitPrices
                        ? RoundToTick(_autoShot.InitialSl)
                        : RoundToTick(BridgeTradeMath.StopPriceFromFill(_autoShot.EntryAvgPrice, _autoShot.IsBuy, slDist, SlBufferTicks, TickSize));
                    foreach (var leg in _autoShot.Legs)
                    {
                        leg.StopPrice = recomputedStop;
                        leg.TpPrice   = _autoShot.UsePayloadExitPrices
                            ? RoundToTick(_autoShot.InitialTp)
                            : RoundToTick(BridgeTradeMath.TargetPrice(_autoShot.EntryAvgPrice, _autoShot.IsBuy, slDist, tpRR[leg.Index], TpBufferTicks, TickSize));
                    }

                    OrderAction exitAction = _autoShot.IsBuy ? OrderAction.Sell : OrderAction.BuyToCover;
                    foreach (var leg in _autoShot.Legs)
                    {
                        SubmitOrderUnmanaged(0, exitAction, OrderType.Limit,      leg.Qty, leg.TpPrice,    0,             leg.OcoId, leg.TpOrderName);
                        SubmitOrderUnmanaged(0, exitAction, OrderType.StopMarket, leg.Qty, 0,              leg.StopPrice, leg.OcoId, leg.StopOrderName);
                    }

                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        RemoveDrawObject("LG_Entry");
                        RemoveDrawObject("LG_Entry_TP");
                        RemoveDrawObject("LG_Entry_T1");
                        RemoveDrawObject("LG_Entry_T2");
                        RemoveDrawObject("LG_Entry_T3");
                        RemoveDrawObject("LG_Entry_SL");

                        if (_autoShot.IsBuy)
                            Draw.ArrowUp(this, "LG_Entry", false, 0, Low[0] - TickSize * 3, Brushes.Cyan);
                        else
                            Draw.ArrowDown(this, "LG_Entry", false, 0, High[0] + TickSize * 3, Brushes.Cyan);

                        Draw.HorizontalLine(this, "LG_Entry_SL", recomputedStop, Brushes.Red);
                        if (_autoShot.Legs.Count == 1)
                        {
                            Draw.HorizontalLine(this, "LG_Entry_TP", _autoShot.Legs[0].TpPrice, Brushes.LimeGreen);
                        }
                        else
                        {
                            for (int i = 0; i < _autoShot.Legs.Count; i++)
                            {
                                Brush brush = i == 0 ? Brushes.LimeGreen : (i == 1 ? Brushes.YellowGreen : Brushes.Chartreuse);
                                Draw.HorizontalLine(this, "LG_Entry_T" + (i + 1), _autoShot.Legs[i].TpPrice, brush);
                            }
                        }
                    }));

                    SaveState();
                    LogEntryFillCsv(_autoShot, time);
                    Log(string.Format("[WebhookBridge/AutoOCO] Entry FULL FILL: avg={0:F4} intended={1:F4} delta={2:F4}",
                        _autoShot.EntryAvgPrice, _autoShot.EntryIntended, _autoShot.EntryAvgPrice - _autoShot.EntryIntended));
                    return;
                }

                // ── B. Exit fill routing ────────────────────────────────────────────
                int  legIdx   = -1;
                bool isTpFill = false;

                for (int i = 0; i < _autoShot.Legs.Count; i++)
                {
                    if (execution.Name == _autoShot.Legs[i].TpOrderName)  { legIdx = i; isTpFill = true;  break; }
                    if (execution.Name == _autoShot.Legs[i].StopOrderName) { legIdx = i; isTpFill = false; break; }
                }

                if (legIdx < 0) return;

                var exitLeg = _autoShot.Legs[legIdx];
                if (exitLeg.State != AutoLegState.Working && exitLeg.State != AutoLegState.MovePending) return;

                if (isTpFill)
                {
                    exitLeg.TargetFilledQty += quantity;
                    if (exitLeg.TargetFilledQty < exitLeg.Qty) { SaveState(); return; }

                    exitLeg.State = AutoLegState.ClosedByTarget;
                    Log(string.Format("[WebhookBridge/AutoOCO] L{0} TP FILL @ {1:F4}", legIdx, price));

                    if (legIdx == 0 && EnableBreakevenStop && !_autoShot.T1Handled)
                        TriggerAutoT1Breakeven();

                    if (legIdx == 1 && _autoShot.T1Handled && !_autoShot.T2Handled)
                        TriggerAutoT2Trail();
                }
                else
                {
                    exitLeg.StopFilledQty += quantity;
                    if (exitLeg.StopFilledQty < exitLeg.Qty) { SaveState(); return; }
                    exitLeg.State = AutoLegState.ClosedByStop;
                    Log(string.Format("[WebhookBridge/AutoOCO] L{0} SL FILL @ {1:F4}", legIdx, price));
                }

                SaveState();
                CheckAutoShotComplete();
            }
            catch (Exception ex)
            {
                Log("[WebhookBridge/AutoOCO] OnExecutionUpdate exception: " + ex.Message);
                _autoRecoveryBlocked = true;
                SaveState();
            }
        }

        /// <summary>
        /// Safety net: whenever the position goes flat for any reason (targets, stops, or a manual
        /// flatten from the platform), cancel whatever exit orders remain and clear the trade.
        /// </summary>
        protected override void OnPositionUpdate(Position position, double averagePrice,
            int quantity, MarketPosition marketPosition)
        {
            if (_autoShot == null) return;
            if (position.Instrument != Instrument) return;
            if (marketPosition != MarketPosition.Flat) return;

            Log("[WebhookBridge/AutoOCO] Position flat via OnPositionUpdate — canceling remaining legs.");
            CancelAllLegOrders();
            ResetAutoShot();
        }
    }
}
