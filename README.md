# TradingView to NinjaTrader 8 Webhook Bridge

[![Tests](https://github.com/lorigard/tradingview-ninjatrader-bridge/actions/workflows/tests.yml/badge.svg)](https://github.com/lorigard/tradingview-ninjatrader-bridge/actions/workflows/tests.yml)

A NinjaScript strategy that turns TradingView alerts into bracketed futures orders in NinjaTrader 8:
a market entry, up to three scale-out legs each protected by its own stop and target, an optional
stop move to breakeven and then a trail as targets fill, account-level risk limits, and recovery of an
in-flight trade after a platform restart.

> **This repository is published for code review.** It is a read-only copy of the bridge from a
> private repository. It is deliberately not a turnkey package: the configuration file, launch
> scripts, setup guide and the indicator that generates the signals are not included, and nobody
> should trade real money with code they have not built and tested themselves.
> © 2026 Lori Gardner. All rights reserved. No license is granted to use, copy or redistribute it.

## The problem

TradingView is where the signal logic lives, but it cannot place orders at a futures broker.
NinjaTrader can, but it has no way to receive a TradingView alert. The only thing TradingView
can do when an alert fires is send an HTTP POST. The bridge is everything between that POST and
a correctly protected position.

"Correctly protected" turned out to be most of the work. Placing an entry is easy. Keeping every
contract covered by a stop through partial fills, scale-outs, stop moves, broker rejections and a
platform restart is where the design effort went.

## How a signal flows

```
TradingView alert()
      │  HTTPS POST, JSON body
      ▼
public tunnel
      │
      ▼
scripts/dispatcher.ps1            drops anything without a known source tag, answers 200 at once
      │
      ▼
BridgeRouter                      one HttpListener inside NinjaTrader, shared by every instance;
      │                           fans the payload out to the instances watching that instrument
      ▼
WebhookBridge.HandleSignal        shared secret, then the gates: entry claim, sizing, risk guard,
      │                           session filter, trend filter, minimum stop distance
      ▼
PlaceAutoOrder                    split the trade into legs, persist it, send the entry
      │
      ▼
OnExecutionUpdate / OnOrderUpdate one OCO stop+target pair per leg, submitted after the fill;
                                  breakeven after target 1, trail after target 2
```

## Where to look

| File | What it shows |
|---|---|
| [WebhookBridge.OrderEvents.cs](src/NinjaTrader/Strategies/WebhookBridge.OrderEvents.cs) | The leg state machine driven by order and execution callbacks |
| [WebhookBridge.Orders.cs](src/NinjaTrader/Strategies/WebhookBridge.Orders.cs) | Entry placement and the cancel-and-resubmit stop moves |
| [WebhookBridge.State.cs](src/NinjaTrader/Strategies/WebhookBridge.State.cs) | Persisting a trade and reconciling it with the broker after a restart |
| [WebhookBridge.Signals.cs](src/NinjaTrader/Strategies/WebhookBridge.Signals.cs) | The gate pipeline every signal passes through |
| [WebhookBridge.Guards.cs](src/NinjaTrader/Strategies/WebhookBridge.Guards.cs) | Drawdown, daily-loss and profit-lock checks |
| [BridgeRouter.cs](src/NinjaTrader/AddOns/BridgeRouter.cs) | One listener for many strategy instances, with a cross-instance entry gate |
| [BridgeTradeMath.cs](src/NinjaTrader/AddOns/BridgeTradeMath.cs) | Sizing and price arithmetic as pure, unit-tested functions |
| [tests/UnitTests](tests/UnitTests) | 80 tests over the math, config parser, payload parser and instrument table |
| [tests/CompileCheck](tests/CompileCheck) | Type-checking NinjaScript outside NinjaTrader, against API stubs |
| [docs/design/architecture.md](docs/design/architecture.md) | Components, signal path, order state machine, threading, recovery, failure handling, security |
| [docs/design](docs/design/README.md) | How the order-execution design changed, and why |

## Design decisions

**One OCO pair per leg, and a new OCO id every time a pair is resubmitted.**
The first scale-out design put all three targets and the stop in one OCO group. In live trading
the first target fill canceled every other exit, and the broker then rejected the replacement
stop because an OCO id cannot be re-used. Part of a position was left without a stop. The current
design gives each leg its own pair and its own id, so a fill on one leg cannot touch another.

**Exit orders are placed only after the entry has filled, and can be priced from that fill.**
The signal's prices are computed on TradingView's bar close; the entry fills a moment later at a
different price. Brackets are therefore submitted only after the entry is completely filled. When
the signal does not carry both a stop and a target price, the stop distance comes from ATR and the
stop and the per-leg targets are measured from the average fill, so risk per contract stays what
it was sized for. When the signal dictates explicit stop and target prices, those are used as
sent, with one shared target for all legs.

**A trade survives a restart.**
A strategy that keeps its trade only in memory orphans live orders when the platform restarts.
The trade is written to disk when it is planned and again at every fill, stop move and error. On
start-up the bridge rebuilds the trade and re-attaches to the orders still working at the broker,
matching by deterministic order names.

**When state cannot be trusted, stop and ask.**
A rejected bracket order, an overfill, an exception in the fill handler, or a restart that finds
only some of a trade's orders all lead to the same place: block new entries and log why. The
bridge does not guess when a position might be partly unprotected.

**One listener, many instances.**
NinjaTrader runs one strategy instance per chart and account. Early versions gave each instance
its own port and kept a port table in sync by hand in three places. Now the first instance opens
a single listener and the rest register with it; routing is by the payload's symbol.

**Settings live in a file, not in the alert.**
TradingView freezes an alert's inputs when the alert is created. Anything configured on that side
means deleting and recreating every alert to change it. The bridge reads one INI file, with
per-instrument sections that override the global values, reloaded when a strategy is re-enabled.

**Pure logic is separated so it can be tested.**
NinjaScript compiles and runs only inside NinjaTrader, which rules out ordinary unit testing of
the strategy. The parts where an error costs money and no platform type is needed (sizing, leg
split, price arithmetic, config and payload parsing) are plain classes with no platform dependency,
with tests that run anywhere. The rest is checked by compiling against hand-written stubs of the
platform API.

## Layout

```
src/NinjaTrader/Strategies/   the strategy, one partial-class file per responsibility
src/NinjaTrader/AddOns/       router, payload, dialog, instrument table, pure math, INI parser, signal-source list
scripts/dispatcher.ps1        the external source filter in front of the router
tests/UnitTests/              xunit tests for the platform-independent code
tests/CompileCheck/           compiles src/ against stubs of the NinjaTrader API
docs/design/                  architecture, design history and platform findings
```

## Running the tests

Requires the .NET 9 SDK. Nothing else: the tests do not need NinjaTrader. Both commands also run
in GitHub Actions on every update (see the badge above).

```
dotnet test tests/UnitTests
dotnet build tests/CompileCheck        # Windows only: the confirmation dialog uses WPF
```

## Known limitations

- **Platform code is verified by hand.** Order placement, callbacks and recovery were exercised
  with a test-signal script (not included) against a simulation account before the reorganization
  described below, not by automated tests.
- **Shared state is not fully synchronized.** Webhooks arrive on thread-pool threads while order
  callbacks arrive on platform threads; trade state is guarded by ordering and by the entry gate,
  not by a single lock.
- **JSON is read with regular expressions.** That is sound for the fixed, flat payload the bridge
  accepts, and would not be for arbitrary JSON.
- **The stubs are not the platform.** A clean compile-check proves the code is internally
  consistent; the authoritative compile is the one inside NinjaTrader.

## How it was made

This was one of my first projects built with Claude Code. I designed the system, directed the
work, and tested it against a simulation account and then live as it grew; Claude Code wrote most
of the code under my direction. The design history in `docs/design` is the real record of how it
got here, including the approaches that were tried and abandoned.

The code was then reorganized for publication: unreachable order paths removed, one large file
split by responsibility, the arithmetic extracted and unit-tested, and comments added. That
reorganization was verified by the unit tests and the compile check in this repository, and by a
line-by-line comparison showing the order logic is unchanged. It has not been re-run inside
NinjaTrader, so the live-tested version is the one before the reorganization.
