# Architecture

How the bridge works today: its parts, the path of a signal, the order state machine,
threading, persistence, failure handling, security, configuration and testing. For how the
order-execution design got here, and what was tried first, see [README.md](README.md).

## Components

```mermaid
flowchart LR
    TV[TradingView alert] -->|HTTPS POST| T[Public tunnel]
    T -->|localhost:8764| D[dispatcher.ps1]
    D -->|localhost:8765| R[BridgeRouter]
    subgraph NT["NinjaTrader 8 process"]
        R --> W1[WebhookBridge<br/>MNQ / account A]
        R --> W2[WebhookBridge<br/>MNQ / account B]
        R --> W3[WebhookBridge<br/>MES / account A]
    end
    W1 & W2 & W3 -->|orders| B[(Broker)]
```

| Component | Responsibility | Deliberately does not |
|---|---|---|
| `scripts/dispatcher.ps1` | The only process the tunnel reaches. Drops payloads whose source tag is not on an allow-list read from a JSON file, answers the sender at once, forwards the rest to the router. Turns `/arm`, `/disarm` and `/mode/*` into command payloads. | Parse trades, hold state, or accept control commands from outside the machine |
| `BridgeRouter` | One `HttpListener` on localhost, shared by every strategy instance in the process. Fans each payload out to the instances registered for its instrument; broadcasts commands to all. Owns the cross-instance entry gate. | Authenticate, size or trade |
| `WebhookBridge` | One NinjaScript strategy instance per chart (instrument) and account. Authenticates the payload, runs the gates, places and manages the trade, persists it. Split into partial-class files by responsibility. | Talk to the network directly |
| `BridgeAlertPayload`, `BridgeTradeMath`, `BridgeIniFile`, `BridgeInstrumentMap` | Pure logic: payload parsing, sizing and price arithmetic, config parsing, contract specs. No platform types, so they are unit-tested outside NinjaTrader. | Touch orders, files or the UI |
| `BridgeConfirmDialog`, `BridgeSignalSourceConverter` | UI: the Semi-mode confirmation window and the Signal Source dropdown. | Decide anything |

Why two hops before NinjaTrader: the dispatcher keeps unknown traffic out of the trading
process entirely, and the router means one port serves any number of instances. An earlier
version gave every instance its own port and kept a port table in sync by hand.

## The payload

A flat JSON object. Two field vocabularies are accepted, because some signal sources cannot be
edited to match the bridge:

```json
{"type":"entry","symbol":"MNQ","side":"BUY","entry":21450.75,"sl":21440.75,"tp":21470.75,
 "qty":0,"trend":"Strong Bullish","source":"Example_v1","secret":"..."}
```

```json
{"ticker":"MNQ1!","action":"buy","price":"21450.75","stop_loss":"21440.75",
 "take_profit":"21470.75","custom1":"Other_v1","custom2":"..."}
```

`type` is `entry` (the default), `poi` / `poi_expired` (draw or remove a price level on the
chart), `cmd` (arm, disarm, set mode) or `test`. A missing or non-numeric price reads as 0,
meaning "not supplied". `qty` of 0 lets the bridge size the trade from dollar risk.

## Path of an entry signal

```mermaid
sequenceDiagram
    autonumber
    participant TV as TradingView
    participant D as dispatcher.ps1
    participant R as BridgeRouter
    participant W as WebhookBridge
    participant UI as Chart thread
    participant BR as Broker

    TV->>D: POST payload
    D->>D: source tag on allow-list?
    D-->>TV: 200 OK (always, before forwarding)
    D->>R: POST payload
    R->>W: HandleSignal (thread pool)
    R-->>D: 200 OK
    W->>W: source matches, secret matches
    W->>R: TryClaimEntry(instrument, account)
    W->>W: build trade, gates (armed, risk, session, trend, min stop, no active trade)
    W->>UI: PlaceAutoOrder (or confirmation dialog in Semi mode)
    UI->>UI: split into legs, save state
    UI->>BR: market entry
    BR-->>W: OnExecutionUpdate (fills accumulate)
    W->>BR: per leg: limit target + stop-market, own OCO id
    BR-->>W: OnOrderUpdate (legs go Working)
```

The gates, in order, inside `HandleSignal`:

1. **Source.** The payload's tag must equal this instance's Signal Source. An instance with
   no Signal Source set refuses everything.
2. **Secret.** Compared in constant time when a secret is configured.
3. **Entry claim.** `BridgeRouter.TryClaimEntry` lets exactly one instance per instrument and
   account proceed. It closes the window between "order sent" and "position visible", in
   which two instances could both see a flat account.
4. **Trade construction.** Instrument lookup, stop and target (from the payload or an ATR
   fallback), and quantity sized from dollar risk and capped.
5. **Armed, risk guard, session filter, trend filter, minimum stop distance, no trade already
   active.** Each gate that rejects logs a reason and releases the entry claim. The one
   exception is the risk guard in Semi mode: the dialog still opens, shows the reason and
   disables its submit buttons, so the operator sees why.

Work that touches orders or the UI is handed to the chart's dispatcher thread, where
`PlaceAutoOrder` re-checks the state it depends on, because it may run later than the gates
did (in Semi mode, after the operator answers).

## Order structure and the leg state machine

A trade (an `AutoShot`) is a market entry plus up to three scale-out legs (`AutoLeg`). Each leg
has its own limit target and stop-market order, linked by its own OCO id. A fill on one leg
can never cancel another leg's orders. The quantity split follows a ratio such as 8:4:3; a
trade too small to split runs as a single leg.

Exit orders are submitted only after the entry has completely filled. Unless the payload
dictated both stop and target prices, the stop and the per-leg targets are then re-measured
from the actual average fill, so the risk per contract is what the trade was sized for.

```mermaid
stateDiagram-v2
    [*] --> PendingInitialSubmit: entry fully filled, OCO pair submitted
    PendingInitialSubmit --> Working: target and stop both accepted
    Working --> MovePending: breakeven or trail (cancel pair, resubmit with new OCO id)
    MovePending --> Working: replacement stop accepted
    Working --> ClosedByTarget: target fully filled
    MovePending --> ClosedByTarget: target fully filled
    Working --> ClosedByStop: stop fully filled
    MovePending --> ClosedByStop: stop fully filled
    PendingInitialSubmit --> Error: order rejected
    Working --> Error: order rejected
    MovePending --> Error: order rejected
    ClosedByTarget --> [*]
    ClosedByStop --> [*]
    Error --> [*]
```

Restart recovery can also set a leg to `Error`; see below. Which callback drives what:

| Callback | Role |
|---|---|
| `OnExecutionUpdate` | Counts fills exactly, including partial fills. Submits the exit brackets on the full entry fill. Closes legs by target or stop, and triggers the stop moves. |
| `OnOrderUpdate` | Keeps each leg's order references current and advances `PendingInitialSubmit` and `MovePending` to `Working`. Does no fill accounting. A rejected exit order marks the leg `Error`. |
| `OnPositionUpdate` | Safety net: whenever the position goes flat, for any reason including a manual flatten, cancels whatever exit orders remain and clears the trade. |

**Stop moves.** After the first target fills, the remaining legs' stops move to the entry
price plus a small offset (breakeven). After the second target fills, the last leg's stop
moves a set percentage of the way from entry to its target (trail). A stop is not amended in
place: the leg's pair is canceled and resubmitted under a fresh OCO id, because the broker
rejects re-use of an id. Before each move, the new stop price is checked against the current
bid or ask; a stop that would trigger immediately is skipped and the old stop stays.

When every leg is closed (or in `Error`), the trade completes: any remaining exit orders are
canceled, the entry claim is released and the trade is removed from the state file.

## Threading model

| Work | Thread |
|---|---|
| Accepting HTTP connections | The router's background listener thread |
| `HandleSignal` and its gates | Thread pool (one work item per request) |
| Entry submission, confirmation dialog, chart drawing | The chart's dispatcher thread (`Dispatcher.BeginInvoke`) |
| Order, execution and position callbacks; exit brackets and stop moves | NinjaTrader's callback threads |
| Risk-guard snapshots, ATR | Bar-update thread |

Shared state and how it is protected:

- **Router subscriber lists**: a `ConcurrentDictionary` of lists, each list locked while it is
  read or changed, and copied before fan-out.
- **Entry gate**: a `ConcurrentDictionary` whose `TryAdd` is atomic, so only one claimant can win.
- **Log file and fill CSV**: one lock each.
- **The active trade**: not under a single lock. It is protected by ordering: the gates read it
  on the thread pool, `PlaceAutoOrder` re-checks it on the chart thread, and the entry gate stops
  a second signal for the same instrument and account from getting that far. This is a known
  limitation, listed in the main README.

## Persistence and restart recovery

A strategy that holds its trade only in memory orphans live orders when the platform restarts.
The bridge writes the whole trade to a small key=value file per account:

- **When**: when the trade is planned (before the entry order is sent), at every fill
  including partial fills, at every stop move and error, and when the trade is cleared.
- **What**: the chart annotation, the trade (side, intended and average entry price, filled
  quantity, initial stop and target, whether the payload set the exits, which stop moves have
  run) and every leg (quantity, prices, OCO id, order names, fill counts, state).
- **Versioning**: the file starts with `state_schema=2`. A file written under any other version
  is ignored rather than misread.

Order objects cannot be saved, so every order has a deterministic name built from the account
tag and the leg index (for example `LgOCO_<account>_L1_SL`). On start-up, recovery rebuilds the
trade from the file and then reconciles it with the orders still working at the broker:

| What recovery finds | Outcome |
|---|---|
| Entry not filled at all | Nothing at risk: clear the trade |
| Entry partly filled | Every leg to `Error`, new entries blocked: flatten by hand |
| Every open leg's target and stop found | Re-attach and resume management (an interrupted stop move resumes as `Working`) |
| No orders found and the position is flat | The trade ended while the platform was down: clear it |
| Anything in between | Missing legs to `Error`, new entries blocked |

The rule throughout: when the bridge cannot be sure a position is protected, it stops and
asks for a human. It never guesses.

## Failure handling

| Situation | What the bridge does |
|---|---|
| Unknown source tag | Dispatcher drops it (still answers 200, so the sender does not retry) |
| Wrong secret | Rejected and logged by the instance |
| Symbol not in the instrument table | Logged; the entry claim is released |
| Router not running | Dispatcher logs "not connected". The alert is lost: the sender has already had its 200. |
| Second instance acting on the same signal | Entry gate refuses it |
| Entry order rejected, or canceled unfilled | Trade cleared. The entry claim expires within 60 seconds. |
| Entry overfilled | Every leg to `Error`; new entries blocked |
| Exit order rejected | That leg to `Error`; new entries blocked, because part of the position may be unprotected |
| Exit order canceled unexpectedly | Warning logged |
| Stop move would trigger immediately | Move skipped; the existing stop stays |
| Exception in the fill handler | New entries blocked: trade state is no longer trustworthy |
| Exception while the strategy starts | Caught and logged. An exception escaping the platform's lifecycle hook would disable the strategy silently. |
| Position flattened by hand | Remaining exit orders canceled, trade cleared |
| Config file missing | Built-in defaults, with a message in the output window |
| Config value that does not parse | That setting becomes zero or false |

"New entries blocked" lasts until the trade is cleared, which happens when the position goes
flat.

## Security model

| Layer | Protection |
|---|---|
| Transport | HTTPS between TradingView and the tunnel. Everything after the tunnel is on localhost. |
| Dispatcher | Source allow-list, read from a file, fail closed: no readable list means the dispatcher does not start. Control paths are refused with 403 when the request carries the tunnel's `X-Forwarded-*` headers, so they work only from the machine itself. |
| Router | Listens on localhost only |
| Instance | Shared secret, compared in constant time; masked before the payload is logged. A Signal Source is required, so an unconfigured instance trades nothing. |
| Operator | Semi mode puts a human confirmation in front of every order |

Not covered, and accepted for a single-user setup:

- TradingView cannot sign requests, so the secret travels in the body. There is no replay
  protection: a captured payload could be re-sent. The entry gate and the one-active-trade rule
  limit the damage to one trade.
- Anything already running on the machine can reach the router and the control paths.
- Leaving the secret empty disables the check. That suits a local test setup, not one
  reachable from outside.

## Configuration

Three layers:

1. **Per instance, in the strategy dialog**: the account, Trade Mode (Auto or Semi), the risk
   guard's account type, and the Signal Source tag.
2. **One INI file for every instance**: sizing, targets, scale-out, risk limits, session and
   trend filters, the secret, the log folder. A `[SYMBOL]` section overrides the global value
   for one instrument. The file is reread whenever a strategy is enabled, so a change needs one
   edit and a disable/enable, not a recompile or new alerts.
3. **The signal-source list**: a JSON array of tags. The dispatcher reads it as its allow-list,
   and the strategy reads it to fill the Signal Source dropdown; one file can serve both.

```ini
# global
MaxDollarRisk=200
ScaleOutSplit=8:4:3
EnableBreakevenStop=true

[MCL]
MaxContracts=2
```

Settings live outside the alert because TradingView freezes an alert's message when the alert
is created: changing a value there means deleting and recreating every alert. The values above
are illustrative; the file used in practice is not part of this repository.

## Testing strategy

| Layer | How it is checked |
|---|---|
| Sizing, leg split, price arithmetic, session windows | Unit tests (`tests/UnitTests`) |
| Payload parsing, secret masking and comparison | Unit tests |
| Config parsing and per-instrument overrides | Unit tests |
| Instrument table | Unit tests |
| Every source file, including the strategy | Compiled against hand-written stubs of the NinjaTrader API (`tests/CompileCheck`), pinned to C# 7.3 so that newer language features cannot slip past the platform's compiler |
| Dispatcher | Run locally against spare ports, with requests imitating the tunnel |
| Order callbacks, the state machine, recovery | By hand on a simulation account and then live, before the code was reorganized for publication. Not automated: they need the platform. |

Both automated layers run in GitHub Actions on every update.

## Known gaps

Recorded rather than hidden:

- Some early exits from order placement do not release the entry claim; the 60-second expiry
  frees the instrument.
- Recovery matches orders by name across the whole account, without also checking the
  instrument.
- The trail after the second target runs only when the breakeven move is enabled.
- In Semi mode, the dialog's two submit buttons place the same order; trade size alone decides
  between scale-out and a single leg.
- An exit order canceled unexpectedly is logged, not acted on.
