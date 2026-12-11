# ATM Verification Spike — Findings

> **Note for readers of the published copy.** These are working notes from April 2026, kept as
> written. The spike strategies and the redesign plan they refer to were throwaway and are not
> included, and the bridge no longer uses platform-managed (ATM) brackets. See
> [README.md](README.md) for where the design ended up.

**Date:** 2026-04-20
**Spike file:** `bridge/NinjaTrader/Strategies/AtmSpike_v2.cs`
**Platform:** NinjaTrader 8, Sim101, MNQ 06-26

---

## Verdict

**YES — `AtmStrategyCreate` + `AtmStrategyChangeStopTarget` supports dynamic
per-order SL and TP price overrides from a Strategy.**

Pine `{{plot()}}` SL/TP values can flow through the bridge into the ATM's
stop and target child orders at submit time. The saved template's static
SL/TP values are overridden on a per-shot basis.

Proof (shot that confirmed it):

- Entry fill: 26813.00 (market order)
- `REQ-SL: 26809.25` (entry − 15 ticks), `REQ-TP: 26820.50` (entry + 30 ticks)
- Log: `OVERRIDDEN | Target-Set: 26820.50 (OK=True) | Stop-Set: 26809.25 (OK=True)`
- Orders tab: Stop1 **Filled at 26809.25** (override price), Target1
  **Cancelled at 26820.50** (override price, cancelled by OCO when stop hit)
- Template defaults (SL=40t, TP=80t) were fully bypassed.

---

## The gotcha that ate a day

`AtmStrategyChangeStopTarget` is documented as
`(stopPrice, targetPrice, fromEntrySignal, atmStrategyId)` — but the
**argument order as actually called in the spike is inverted from the
documented signature** for the call to take effect. What empirically works:

```csharp
// Target override — target price goes in the FIRST slot:
AtmStrategyChangeStopTarget(reqTargetPrice, 0, "Target1", atmStrategyId);

// Stop override — stop price goes in the SECOND slot:
AtmStrategyChangeStopTarget(0, reqStopPrice, "Stop1", atmStrategyId);
```

What silently no-ops (returns `true`, price never changes):

```csharp
// WRONG — target price in second slot, stop price in first
AtmStrategyChangeStopTarget(0, reqTargetPrice, "Target1", atmStrategyId);
AtmStrategyChangeStopTarget(reqStopPrice, 0, "Stop1",  atmStrategyId);
```

Both forms return `true`. Only the first form actually moves the price.
There is no error in the NT8 Log when the wrong form is used.

---

## Other gotchas discovered

1. **Child order naming** — live ATM children are named literally `Entry`,
   `Stop1`, `Target1` (mixed case) in `Account.Orders`. Leg-name
   matching on `AtmStrategyChangeStopTarget` appears to be case-insensitive
   (`"TARGET1"` and `"Target1"` both return `true`), so casing is not the
   failure mode — argument order is.

2. **Stop1 steady state is `Accepted`, not `Working`.** The ATM stop child
   stays in `OrderState.Accepted` for its entire lifetime and never
   transitions to `Working`, yet it fills normally when price touches it.
   `FindChildOrder` must accept both `Working` and `Accepted` states —
   waiting only on `Working` will hang forever for the stop leg.

3. **Target1 reaches `Working` normally.** Same find logic applies, but
   `Working` is the observed state there.

4. **Override must fire after entry fill.** Calling
   `AtmStrategyChangeStopTarget` inside the `AtmStrategyCreate` callback
   fails with "Order name 'X' is invalid" — the child orders don't exist
   yet at that moment. Poll `GetAtmStrategyMarketPosition` and fire the
   override once position transitions Flat → Long/Short.

5. **Single-call form is rejected.** Passing the entry-order GUID as the
   third argument in an attempt to update both legs in one call returns
   `false` with `'AtmStrategyChangeStopTarget' method error: Order name
   '<guid>' is invalid`. Use two separate calls — one per leg.

6. **`OnOrderUpdate` / `OnPositionUpdate` do NOT fire** for ATM-managed
   child orders. Polling is required.

7. **Prices must be tick-aligned** via
   `Instrument.MasterInstrument.RoundToTickSize(...)` before passing to
   `AtmStrategyChangeStopTarget`.

8. **Template `Stop strategy` field must be `None`** for external price
   overrides to take effect. Setting it to a non-None custom sub-strategy
   (e.g., Auto Breakeven / Auto Trail) causes **both** legs' overrides to
   silently no-op. If custom BE/trail logic is needed, it must be driven
   by the Strategy via repeated `AtmStrategyChangeStopTarget` calls, not
   by the template's built-in sub-strategy.

9. **`atmStrategyId` and `atmOrderId` must be pre-generated** via
   `GetAtmStrategyUniqueId()` or `Guid.NewGuid().ToString()` and passed
   into `AtmStrategyCreate`. Both work.

10. **Fresh GUIDs per shot avoid the OCO-ID-reuse rejection** that killed
    the v3.0 `SubmitOrderUnmanaged` design. Each `AtmStrategyCreate` gets
    its own internal OCO group — no reuse, no broker rejection.

---

## Spike #3 — repeated `AtmStrategyChangeStopTarget` calls

**Spike file:** `bridge/NinjaTrader/Strategies/AtmSpike_v3.cs`
**Verdict: PASS.** Multi-call primitive works.

Proof from one shot (MNQ 06-26, Sim101):

- Entry 26825.00, initial override: Target→26850.25, Stop→26819.25 (ok=True/True)
- Price moved to entry +6t → **T1 trigger fired**: `Stop→BE 26825.25 (ok=True)` —
  second call on same atmStrategyId, SL moved to BE.
- Price moved to entry +10t → **T2 trigger fired**: `Stop→Trail 26837.75 (ok=True)` —
  **third call on same atmStrategyId**.

Three successive `AtmStrategyChangeStopTarget` calls on the same ATM, all
returned `true`. **No "OCO ID cannot be reused" rejection** — the exact
broker failure mode from the v3.0 `SubmitOrderUnmanaged` design that
triggered this whole redesign.

### Side-of-market guard confirmed (gotcha for production)

On the T2 call, NT8 showed a popup error:
> *Sim101, Stop price can't be changed above the market. affected Order:
> Sell 1 StopMarket @ 26825.25*

The spike's synthetic T2 trigger fired at entry + 10t of favorable move,
but the computed trail SL (entry + 50% × TP distance = entry + 50t) was
40 ticks **above** the current bid. NT8 correctly rejected the invalid
stop-side change.

Important: **the call itself still returned `true`**. Returned-true means
"the order was found and the change was attempted." It does NOT mean the
price change was accepted by the order manager. The popup error appears
separately from the return value.

In real production, T2 would fire on an actual partial-fill event — by
definition price has reached T2, so trailing SL to a fraction of
(entry → T2) lands below market, not above. The spike's price-triggered
T2 just made the invariant easy to violate. Still, production code must:

1. Compute proposed SL before calling `AtmStrategyChangeStopTarget`.
2. For longs: reject if `newSl >= GetCurrentBid(0)`.
3. For shorts: reject if `newSl <= GetCurrentAsk(0)`.
4. Log the rejection and leave the previous SL in place.

### Minor production note

The spike uses `Close[0]` at arm time as its entry price for BE
computation. This is 0.25–0.5pt off from the actual ATM fill price on
MNQ because the fill happens on the next tick. Production code must
read the actual entry fill price from the ATM (e.g., track the `Entry`
child order's `AverageFillPrice` when state transitions to `Filled`)
rather than pre-computing from `Close[0]`.

---

## Final verdict

All spike questions answered. ATM-based redesign is green-lit.

- Dynamic per-trade SL/TP: ✅ works (argument order is the trap)
- Fresh atmId per shot avoids OCO-ID-reuse rejection: ✅ confirmed
- Repeated stop moves across the trade lifetime: ✅ 3 calls on one atmId
- NT8 side-of-market guard behaves cleanly: ✅ error popup, call returns
  true, previous SL preserved

Next: full bridge redesign — see `atm-redesign-plan.md`.

---

## Production-readiness notes for the bridge redesign

- **Timeout / retry on `FindChildOrder`** — in production, add a small
  retry counter so that if the child orders are delayed appearing in
  `Account.Orders` after a high-volatility fill, we don't fire the
  override against `null` and skip the override entirely.
- **Verify override took effect** — because the call silently no-ops on
  wrong argument order, production code should read the child's
  `LimitPrice` / `StopPrice` back after the call and log a discrepancy
  if the price wasn't actually moved. Don't trust `return=true` alone.
- **Keep the argument-order comment in the code forever** — this is a
  trap that will re-bite any future maintainer who reads the NT8 docs.

---

## Decision

Proceed to Spike #2 (native ATM auto-BE / auto-trail evaluation) and
then Spike #3 (custom management via repeated
`AtmStrategyChangeStopTarget`) per the approved plan. Do not green-light
the full ATM redesign until those are complete.

---

## Spike #4 — parallel multi-ATM scale-out (Path B)

**Spike file:** `bridge/NinjaTrader/Strategies/AtmSpike_v4.cs`
**Date:** 2026-04-20
**Verdict: PASS (mechanical); qty constraint confirmed.**

### Why this spike

Path A (one multi-target template) was rejected after the NT8 API
research confirmed `AtmStrategyCreate` has only one overload with NO
qty parameter — template-saved quantities are fixed. For dynamic
per-trade scale-out, production needs to submit **N single-target ATMs
in parallel**, one per leg, each with its own qty.

Spike #4 answered: does that actually work across parallel submit,
OCO isolation, stop fan-out, and fill-drift tolerance?

### Test shot (MNQ 06-26, Sim101, pre-T1 SL hit)

Arm: buy, arm~26825.5, sharedSL=26819.50 (24t), legs requested
5/3/2 at TP +30t/+60t/+100t.

```
[AtmSpike_v4] CREATE #1 qty=5 tp=26833.00 atmId=88e6e7a1...
[AtmSpike_v4] CREATE #2 qty=3 tp=26840.50 atmId=f9a305de...
[AtmSpike_v4] CREATE #3 qty=2 tp=26850.50 atmId=87fdbaea...
[AtmSpike_v4] CREATE-ACK #1 ok
[AtmSpike_v4] CREATE-ACK #2 ok
[AtmSpike_v4] CREATE-ACK #3 ok
[AtmSpike_v4] OVERRIDE #1 fill=26825.75 (driftVsLeg1=0.0t) | Target→26833.00 (ok=True) | Stop→26819.50 (ok=True)
[AtmSpike_v4] OVERRIDE #2 fill=26825.50 (driftVsLeg1=-1.0t) | Target→26840.50 (ok=True) | Stop→26819.50 (ok=True)
[AtmSpike_v4] OVERRIDE #3 fill=26825.50 (driftVsLeg1=-1.0t) | Target→26850.50 (ok=True) | Stop→26819.50 (ok=True)
[AtmSpike_v4] LEG-FLAT #1, #2, #3 all at 23:53:50, px=26819.50
[AtmSpike_v4] SHOT COMPLETE — fills: #1=26825.75, #2=26825.50, #3=26825.50
```

### What worked

1. **Parallel submit** — 3 `AtmStrategyCreate` calls fired in immediate
   succession, all returned `NoError`, 3 distinct atmIds, 3 distinct
   OCO ids visible in Orders tab.
2. **Per-leg override** — each leg's Target1 was moved to its own TP
   price (26833 / 26840.50 / 26850.50); all three Stop1 overrides
   landed on the shared SL (26819.50); all `ok=True`.
3. **OCO isolation** — 3 independent Stop1 / Target1 pairs in Orders
   tab, each with its own OCO id; no cross-talk.
4. **All-stops-fire on SL** — when price hit sharedSL, all 3 Stop1s
   filled simultaneously, all 3 Target1s cancelled via their own OCOs,
   position flat cleanly with zero orphans.
5. **Fill-drift** — leg #1 fill at 26825.75, legs #2 and #3 at 26825.50
   (−1 tick vs leg #1). Sub-tick drift across 3 parallel market entries
   on MNQ is acceptable; per-leg BE anchors are fine.
6. **Shot-complete detection** — all 3 LEG-FLAT transitions detected on
   the same poll tick, SHOT COMPLETE logged, state reset cleanly.

### The qty constraint (research prediction confirmed in practice)

The Orders tab showed **3 entry fills of qty=1 each** — total position
= 3 contracts, **not** the requested 5/3/2. The template
(`TV_Bridge_Standard`) has qty=1 baked in, and since `AtmStrategyCreate`
has no qty parameter, the template wins.

This is not a spike failure — it is the NT8 API research landing in
live behavior. A supplementary research pass (documented in the
conversation log) confirmed there is **no supported path** to bolt a
custom-qty entry onto ATM-engine management:

- SubmitOrderUnmanaged + AtmStrategyChangeStopTarget: NOT supported —
  ATM management binds to orders created via `AtmStrategyCreate` only.
- EnterLong/EnterShort (Managed approach) + ATM attach: NOT supported
  — mixing Managed and ATM approaches is unsupported.
- Template qty runtime override: does not exist.
- Programmatic `AtmStrategy` / `AtmStrategyBuilder` construction: no
  public API.

### Implication — 6-template Path B

With ratio 8:4:3 and `MaxContracts=10`, the max per-leg qty the bridge
would compute is 6. Production will ship **six single-target ATM
templates**, one per qty value 1–6:

| Template | Qty |
|---|---|
| `TV_Bridge_q1` | 1 |
| `TV_Bridge_q2` | 2 |
| `TV_Bridge_q3` | 3 |
| `TV_Bridge_q4` | 4 |
| `TV_Bridge_q5` | 5 |
| `TV_Bridge_q6` | 6 |

Bridge selects the template per leg based on computed leg-qty. Ratio
changes (INI `ScaleOutSplit`) stay in bridge code only — never require
template edits. If `MaxContracts` is later raised above 10, the matrix
must be extended (e.g., add `TV_Bridge_q7`…`TV_Bridge_q10`).

### Final verdict

**Path B greenlit for production.** Spike #4 proved the multi-ATM
pattern is mechanically sound. The only constraint is the
one-template-per-qty requirement, which is a bounded one-time setup.

Proceed to the redesign plan — see `atm-redesign-plan.md`.
