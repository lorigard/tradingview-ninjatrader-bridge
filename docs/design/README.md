# Design history: how order execution got to its current shape

The bridge's order path was rewritten twice, with one further approach explored and set aside.
This page records what each design was, what broke it, and what the current design took from it.
For how the current system works in detail, see [architecture.md](architecture.md).

## 1. Single bracket

A market entry followed by one OCO pair: a limit target and a stop, both for the full quantity.

It worked, and it is the shape most webhook bridges stop at. It could not scale out of a position,
and its breakeven move had to cancel and resubmit protection for the whole position at once.

## 2. Shared-OCO scale-out

A market entry, three limit targets with different quantities, and one stop for the full
quantity, all in a single OCO group. A second strategy watched position size and submitted a
breakeven stop into the same group when the first target filled.

This failed in live trading, for two reasons that no amount of tightening could fix:

1. **A plain OCO group is cancel-all-on-any-fill.** When target 1 filled, targets 2 and 3 were
   canceled along with the stop.
2. **An OCO id cannot be re-used.** The replacement breakeven stop was submitted under the same
   group id and the broker rejected it. Contracts were left open without a stop and had to be
   flattened by hand.

## 3. Platform-managed brackets (explored, then set aside)

NinjaTrader has a built-in bracket manager (its "ATM strategies") with native partial-fill
handling. A series of throwaway spike strategies tested whether a NinjaScript strategy could drive
it with per-trade prices. [atm-spike-findings.md](atm-spike-findings.md) is the lab notebook from
those spikes; the spike code itself is not kept.

The findings that mattered:

- Per-trade stop and target prices can be pushed into a platform-managed bracket, but the
  argument order that actually works is the reverse of the documented signature, and the wrong
  order fails silently while returning success.
- Order and position callbacks do not fire for platform-managed orders, so everything has to be
  polled.
- The bracket's quantity comes from a saved template and cannot be set at runtime. Dynamic
  scale-out therefore needs one template per possible leg quantity.
- Re-attaching to an in-flight platform-managed trade after a restart was never solved; the
  fallback was to flatten by hand.

It worked on a simulation account, but the template-per-quantity requirement and the lack of
restart recovery made it a poor fit for unattended trading.

## 4. Current design: one OCO pair per leg

The bridge submits and tracks every order itself. Each scale-out leg has its own stop and target
in its own OCO group, so a fill on one leg never touches another. A stop move cancels that leg's
pair and resubmits it under a fresh group id. Because the bridge owns the orders, it receives
every callback, can persist the full trade, and can re-attach to working orders after a restart.

What each earlier attempt contributed:

| From | Kept |
|---|---|
| Single bracket | Market entry followed by broker-side OCO protection; nothing depends on the bridge staying alive for a stop to work |
| Shared-OCO scale-out | The scale-out ratios and the breakeven/trail rules; the lesson that group ids are single-use |
| Platform-managed brackets | Side-of-market checks before moving a stop; verifying a change took effect instead of trusting a return value; tick-rounding every price |
