//
// WebhookBridge.Orders.cs — AutoOCO order placement and stop management.
//
// Vocabulary
//   shot   one trade: a market entry plus its exit legs (AutoShot)
//   leg    one scale-out slice: a quantity with its own target, stop and OCO id (AutoLeg)
//   L0..L2 leg indexes; L0 has the nearest target
//   T1..T3 the same legs counted from one, as targets: T1/TP1 is L0's target, T3/TP3 is L2's
//          (so the local named leg2 in TriggerAutoT2Trail is the leg holding target 3)
//   AutoOCO the name of this order path (bridge-submitted OCO brackets). It is used in both Auto
//          and Semi trade modes; the "Auto" in AutoShot, AutoLeg and PlaceAutoOrder is this name,
//          not the trade mode.
//
// Design rule learned the hard way: one OCO pair per leg, and a fresh OCO id every time a pair
// is resubmitted. The broker treats a shared OCO id as cancel-all-on-any-fill and rejects re-use
// of an id, which is what broke the first scale-out design in live trading.
//

using System;
using System.Collections.Generic;
using System.Linq;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.AddOns;

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class WebhookBridge
    {
        /// <summary>Rounds a price to the instrument's tick grid. Brokers reject off-tick prices.</summary>
        private double RoundToTick(double price)
        {
            return Instrument.MasterInstrument.RoundToTickSize(price);
        }

        /// <summary>
        /// Starts an AutoOCO trade: validates, splits the quantity into up to three scale-out
        /// legs, records the planned trade, persists it, and submits the market entry.
        /// </summary>
        /// <remarks>
        /// Exit brackets are NOT submitted here. They are submitted from
        /// <see cref="OnExecutionUpdate"/> once the entry is completely filled, so their quantities
        /// can never exceed the position and, unless the payload dictated explicit exit prices, their
        /// prices are anchored to the real fill. State is saved before the entry order goes out, so
        /// a crash between the two leaves a record.
        /// </remarks>
        private void PlaceAutoOrder(BridgeTradeSignal signal)
        {
            try
            {
                // Re-checked here on purpose: this runs later on the chart dispatcher (and in Semi mode
                // after the operator has answered the dialog), so the state HandleSignal saw may have changed.
                if (_autoShot != null)    { Log("[WebhookBridge/AutoOCO] PlaceAutoOrder: _autoShot already active.");           return; }
                if (_autoRecoveryBlocked) { Log("[WebhookBridge/AutoOCO] PlaceAutoOrder: recovery blocked — reset required."); return; }
                if (!string.Equals(EntryFillPolicy, "WaitForFull", StringComparison.OrdinalIgnoreCase))
                { Log("[WebhookBridge/AutoOCO] PlaceAutoOrder: EntryFillPolicy not WaitForFull."); return; }

                int slTicks = (int)Math.Round(Math.Abs(signal.Entry - signal.Sl) / TickSize);
                if (slTicks < MinSlTicks)
                {
                    Log(string.Format("[WebhookBridge/AutoOCO] ORDER BLOCKED -- SL too tight: {0} ticks (min {1})", slTicks, MinSlTicks));
                    return;
                }

                int totalQty = signal.Qty;
                if (totalQty <= 0)
                {
                    Log("[WebhookBridge/AutoOCO][SIZE] totalQty <= 0 — no trade placed.");
                    return;
                }
                bool singleLegMode = totalQty < MinQtyForScaleOut;
                int[] legQtys;
                if (singleLegMode)
                {
                    if (!AllowSingleLeg)
                    {
                        Log(string.Format("[WebhookBridge/AutoOCO][SIZE] qty {0} < MinQtyForScaleOut {1} — single-leg blocked (AllowSingleLeg=false).", totalQty, MinQtyForScaleOut));
                        BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
                        return;
                    }
                    Log(string.Format("[WebhookBridge/AutoOCO][SIZE] qty {0} < MinQtyForScaleOut {1} — single-leg mode (all {0}ct on L0).", totalQty, MinQtyForScaleOut));
                    legQtys = new int[] { totalQty, 0, 0 };
                }
                else
                {
                    legQtys = BridgeTradeMath.ComputeLegQuantities(totalQty, ScaleOutSplitStr);
                    if (legQtys[0] < 1 || legQtys[1] < 1 || legQtys[2] < 1)
                    {
                        Log(string.Format("[WebhookBridge/AutoOCO][SIZE] Leg split invalid: {0}/{1}/{2} — no trade placed.", legQtys[0], legQtys[1], legQtys[2]));
                        return;
                    }
                }

                bool   isBuy     = signal.Side == "BUY";
                double slDist    = Math.Abs(signal.Entry - signal.Sl);

                double rawBufferedSl = signal.UsePayloadExitPrices ? signal.Sl : BridgeTradeMath.BufferedStopPrice(signal.Sl, isBuy, SlBufferTicks, TickSize);
                double orderSl       = RoundToTick(rawBufferedSl);
                double[] tpPrices = new double[]
                {
                    signal.UsePayloadExitPrices ? RoundToTick(signal.Tp) : RoundToTick(BridgeTradeMath.TargetPrice(signal.Entry, isBuy, slDist, Tp1RR, TpBufferTicks, TickSize)),
                    signal.UsePayloadExitPrices ? RoundToTick(signal.Tp) : RoundToTick(BridgeTradeMath.TargetPrice(signal.Entry, isBuy, slDist, Tp2RR, TpBufferTicks, TickSize)),
                    signal.UsePayloadExitPrices ? RoundToTick(signal.Tp) : RoundToTick(BridgeTradeMath.TargetPrice(signal.Entry, isBuy, slDist, Tp3RR, TpBufferTicks, TickSize))
                };

                string      entryName   = "LgOCO_" + _instanceTag + "_Entry";
                OrderAction entryAction = isBuy ? OrderAction.Buy : OrderAction.SellShort;

                var shot = new AutoShot
                {
                    IsBuy             = isBuy,
                    Side              = signal.Side,
                    Source            = signal.Source,
                    NtInstrument      = signal.NtInstrument,
                    EntryIntended     = signal.Entry,
                    EntryAvgPrice     = 0,
                    EntryFillValueSum = 0,
                    EntryFilledQty    = 0,
                    TotalQty          = totalQty,
                    PointValue        = signal.PointValue,
                    InitialSl         = signal.Sl,
                    InitialTp         = signal.Tp,
                    UsePayloadExitPrices = signal.UsePayloadExitPrices,
                    T1Handled         = false,
                    T2Handled         = false,
                    Legs              = new List<AutoLeg>()
                };
                for (int i = 0; i < 3; i++)
                {
                    if (legQtys[i] < 1) continue;
                    string ocoId = "LgOCO_" + _instanceTag + "_L" + i + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    shot.Legs.Add(new AutoLeg
                    {
                        Index            = i,
                        Qty              = legQtys[i],
                        TpPrice          = tpPrices[i],
                        InitialStopPrice = orderSl,
                        StopPrice        = orderSl,
                        OcoId            = ocoId,
                        TpOrderName      = "LgOCO_" + _instanceTag + "_L" + i + "_TP",
                        StopOrderName    = "LgOCO_" + _instanceTag + "_L" + i + "_SL",
                        TpOrder          = null,
                        StopOrder        = null,
                        TargetFilledQty  = 0,
                        StopFilledQty    = 0,
                        State            = AutoLegState.PendingInitialSubmit
                    });
                }

                _autoShot = shot;
                SaveState();

                SubmitOrderUnmanaged(0, entryAction, OrderType.Market, totalQty, 0, 0, string.Empty, entryName);

                Log(string.Format("[WebhookBridge/AutoOCO][BUFFER] side={0} rawSL={1:F4} bufferTicks={2} tickSize={3:F4} rawBufferedSL={4:F4} roundedSL={5:F4}",
                    signal.Side, signal.Sl, SlBufferTicks, TickSize, rawBufferedSl, orderSl));

                if (singleLegMode)
                    Log(string.Format("[WebhookBridge/AutoOCO] ARM {0} {1}x {2}  SL={3:F4}  TP={4:F4}({1}ct) [single-leg]",
                        signal.Side, totalQty, signal.NtInstrument, orderSl, tpPrices[0]));
                else
                    Log(string.Format("[WebhookBridge/AutoOCO] ARM {0} {1}x {2}  SL={3:F4}  TP1={4:F4}({5}ct) TP2={6:F4}({7}ct) TP3={8:F4}({9}ct)",
                        signal.Side, totalQty, signal.NtInstrument, orderSl,
                        tpPrices[0], legQtys[0], tpPrices[1], legQtys[1], tpPrices[2], legQtys[2]));
            }
            catch (Exception ex)
            {
                Log("[WebhookBridge/AutoOCO] PlaceAutoOrder exception: " + ex.Message);
                if (_autoShot != null && _autoShot.EntryFilledQty == 0)
                {
                    _autoShot = null;
                    SaveState();
                }
            }
        }

        /// <summary>Clears the active trade, lifts any recovery block, releases the cross-instance entry claim and persists the empty state.</summary>
        private void ResetAutoShot()
        {
            BridgeRouter.ReleaseEntry(InstrumentRoot, ExpectedAccount);
            _autoShot            = null;
            _autoRecoveryBlocked = false;
            SaveState();
        }

        /// <summary>Ends the trade once every leg has reached a terminal state (target, stop or error).</summary>
        private void CheckAutoShotComplete()
        {
            if (_autoShot == null) return;
            foreach (var leg in _autoShot.Legs)
            {
                if (leg.State != AutoLegState.ClosedByTarget &&
                    leg.State != AutoLegState.ClosedByStop   &&
                    leg.State != AutoLegState.Error) return;
            }
            string summary = string.Join(", ", _autoShot.Legs.Select(l => string.Format("L{0}={1}", l.Index, l.State)));
            Log("[WebhookBridge/AutoOCO] SHOT COMPLETE: " + summary);
            CancelAllLegOrders();
            ResetAutoShot();
        }

        /// <summary>
        /// Cancels every exit order belonging to the trade, both those the bridge holds references
        /// to and any found by name on the account, so no order can outlive its position.
        /// </summary>
        private void CancelAllLegOrders()
        {
            if (_autoShot == null) return;
            foreach (var leg in _autoShot.Legs)
            {
                if (leg.TpOrder != null)   { CancelOrder(leg.TpOrder);   leg.TpOrder   = null; }
                if (leg.StopOrder != null) { CancelOrder(leg.StopOrder); leg.StopOrder = null; }

                var liveTps = Account.Orders.Where(o =>
                    o.Name == leg.TpOrderName &&
                    o.Instrument.MasterInstrument.Name == Instrument.MasterInstrument.Name &&
                    (o.OrderState == OrderState.Working || o.OrderState == OrderState.Accepted)).ToList();
                foreach (var o in liveTps)
                {
                    Log(string.Format("[WebhookBridge/AutoOCO] Cancelling orphaned TP L{0} before reset.", leg.Index));
                    CancelOrder(o);
                }

                var liveStops = Account.Orders.Where(o =>
                    o.Name == leg.StopOrderName &&
                    o.Instrument.MasterInstrument.Name == Instrument.MasterInstrument.Name &&
                    (o.OrderState == OrderState.Working || o.OrderState == OrderState.Accepted)).ToList();
                foreach (var o in liveStops)
                {
                    Log(string.Format("[WebhookBridge/AutoOCO] Cancelling orphaned stop L{0} before reset.", leg.Index));
                    CancelOrder(o);
                }
            }
        }

        /// <summary>
        /// After target 1 fills, moves the stop on the remaining legs to entry plus an offset.
        /// A stop cannot be amended across an OCO group here, so each leg's pair is cancelled and
        /// resubmitted under a fresh OCO id (ids cannot be re-used). The leg sits in MovePending
        /// until the new stop is accepted.
        /// </summary>
        /// <remarks>
        /// If the new stop would sit on the wrong side of the market the move is skipped and the
        /// original stop stays; an immediately-triggered stop would be worse than a wide one.
        /// </remarks>
        private void TriggerAutoT1Breakeven()
        {
            _autoShot.T1Handled = true;  // set first — prevents re-entry on concurrent callbacks
            double bePrice = RoundToTick(BridgeTradeMath.BreakevenStopPrice(
                _autoShot.EntryAvgPrice, _autoShot.IsBuy, ScaleOutSlToBEOffsetTicks, TickSize));
            foreach (var leg in _autoShot.Legs)
            {
                if (leg.Index == 0) continue;
                if (leg.State != AutoLegState.Working && leg.State != AutoLegState.MovePending) continue;

                if (leg.TpOrder == null || leg.StopOrder == null)
                {
                    Log(string.Format("[WebhookBridge/AutoOCO][T1] Null order ref L{0} — skipping BE move.", leg.Index));
                    continue;
                }

                bool stopSafe = _autoShot.IsBuy
                    ? (GetCurrentBid(0) > 0 && bePrice < GetCurrentBid(0))
                    : (GetCurrentAsk(0) > 0 && bePrice > GetCurrentAsk(0));
                if (!stopSafe)
                {
                    Log(string.Format("[WebhookBridge/AutoOCO][T1] BE SKIPPED L{0} — side-of-market (bePrice={1:F4})", leg.Index, bePrice));
                    continue;
                }

                var oldTp  = leg.TpOrder;
                var oldSl  = leg.StopOrder;
                leg.TpOrder   = null;
                leg.StopOrder = null;
                leg.State     = AutoLegState.MovePending;
                leg.StopPrice = bePrice;
                leg.OcoId     = "LgOCO_" + _instanceTag + "_L" + leg.Index + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);

                if (oldTp != null) CancelOrder(oldTp);
                if (oldSl != null) CancelOrder(oldSl);

                OrderAction exitAction = _autoShot.IsBuy ? OrderAction.Sell : OrderAction.BuyToCover;
                SubmitOrderUnmanaged(0, exitAction, OrderType.Limit,      leg.Qty, leg.TpPrice,    0,             leg.OcoId, leg.TpOrderName);
                SubmitOrderUnmanaged(0, exitAction, OrderType.StopMarket, leg.Qty, 0,              leg.StopPrice, leg.OcoId, leg.StopOrderName);

                Log(string.Format("[WebhookBridge/AutoOCO][T1] BE L{0} stop → {1:F4}", leg.Index, bePrice));
            }
            SaveState();
        }

        /// <summary>
        /// After target 2 fills, tightens the stop on the final leg to a fraction of the distance
        /// from entry to its target, using the same cancel-and-resubmit move as breakeven.
        /// </summary>
        private void TriggerAutoT2Trail()
        {
            _autoShot.T2Handled = true;  // set first — prevents re-entry on concurrent callbacks
            if (_autoShot.Legs.Count < 3) return;

            var leg2 = _autoShot.Legs[2];
            if (leg2.State != AutoLegState.Working && leg2.State != AutoLegState.MovePending) return;

            // Guard: TP2 and TP3 are at the same price — L2 will fill at the same target as L1.
            // Submitting a new trailing stop creates a live order against a position that is already
            // fully exited, with no reliable way to cancel it before it fills short.
            // L2's existing TP and stop remain in place; OCO cancels the stop when the TP fills.
            if (leg2.TpPrice == _autoShot.Legs[1].TpPrice)
            {
                Log("[WebhookBridge/AutoOCO][T2] TP2==TP3 — skipping trail, L2 closes at target.");
                return;
            }

            // Defensive: L2's target has already filled completely. The state check and the
            // equal-price guard above normally return first; if this is ever reached, cancel L2's
            // remaining orders and do not submit a new stop that would outlive the position.
            if (leg2.TargetFilledQty >= leg2.Qty)
            {
                Log("[WebhookBridge/AutoOCO][T2] L2 already fully filled — cancelling orders, no trail resubmit.");
                var cancelTp2 = leg2.TpOrder;
                var cancelSl2 = leg2.StopOrder;
                leg2.TpOrder   = null;
                leg2.StopOrder = null;
                if (cancelTp2 != null) CancelOrder(cancelTp2);
                if (cancelSl2 != null) CancelOrder(cancelSl2);
                return;
            }

            if (leg2.TpOrder == null || leg2.StopOrder == null)
            {
                Log("[WebhookBridge/AutoOCO][T2] Null order ref L2 — skipping trail move.");
                return;
            }

            double trail = RoundToTick(BridgeTradeMath.TrailStopPrice(
                _autoShot.EntryAvgPrice, leg2.TpPrice, ScaleOutTp3SlAfterTp2HitsPct));

            if (trail == leg2.StopPrice)
            {
                Log(string.Format("[WebhookBridge/AutoOCO][T2] Trail unchanged at {0:F4} — skipping replace.", trail));
                return;
            }

            bool stopSafe = _autoShot.IsBuy
                ? (GetCurrentBid(0) > 0 && trail < GetCurrentBid(0))
                : (GetCurrentAsk(0) > 0 && trail > GetCurrentAsk(0));
            if (!stopSafe)
            {
                Log(string.Format("[WebhookBridge/AutoOCO][T2] TRAIL SKIPPED — side-of-market (trail={0:F4})", trail));
                return;
            }

            var oldTp2  = leg2.TpOrder;
            var oldSl2  = leg2.StopOrder;
            leg2.TpOrder   = null;
            leg2.StopOrder = null;
            leg2.State     = AutoLegState.MovePending;
            leg2.StopPrice = trail;
            leg2.OcoId     = "LgOCO_" + _instanceTag + "_L2_" + Guid.NewGuid().ToString("N").Substring(0, 8);

            if (oldTp2 != null) CancelOrder(oldTp2);
            if (oldSl2 != null) CancelOrder(oldSl2);

            OrderAction exitAction = _autoShot.IsBuy ? OrderAction.Sell : OrderAction.BuyToCover;
            SubmitOrderUnmanaged(0, exitAction, OrderType.Limit,      leg2.Qty, leg2.TpPrice, 0,     leg2.OcoId, leg2.TpOrderName);
            SubmitOrderUnmanaged(0, exitAction, OrderType.StopMarket, leg2.Qty, 0,            trail, leg2.OcoId, leg2.StopOrderName);

            Log(string.Format("[WebhookBridge/AutoOCO][T2] TRAIL L2 stop → {0:F4} ({1}%)", trail, ScaleOutTp3SlAfterTp2HitsPct));
            SaveState();
        }
    }
}
