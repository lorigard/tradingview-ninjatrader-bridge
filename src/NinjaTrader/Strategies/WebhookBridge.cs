//
// WebhookBridge.cs — NinjaTrader 8 strategy: TradingView webhook alerts to bracketed futures orders
//
// What it is
//   A NinjaScript strategy that receives trade signals over HTTP and executes them: a market
//   entry, then up to three scale-out legs, each protected by its own OCO stop/target pair,
//   with the stop optionally moved to breakeven after the first target and trailed after the second.
//   One instance runs per chart (instrument) and account.
//
// How a signal flows
//   TradingView alert -> public tunnel -> dispatcher.ps1 (source allow-list)
//     -> BridgeRouter (one in-process HttpListener, fans out by instrument)
//     -> WebhookBridge.HandleSignal (authentication and risk gates)
//     -> PlaceAutoOrder -> OnExecutionUpdate / OnOrderUpdate (bracket state machine)
//
// How the class is organised (one partial-class file per responsibility)
//   WebhookBridge.cs              properties, settings, trade state types, lifecycle (this file)
//   WebhookBridge.Config.cs       shared INI configuration
//   WebhookBridge.Guards.cs       risk guard, trend filter, session filter
//   WebhookBridge.Signals.cs      webhook handling, signal building, confirmation dialog
//   WebhookBridge.Orders.cs       entry placement, breakeven and trailing stop moves
//   WebhookBridge.OrderEvents.cs  order, execution and position callbacks (the state machine)
//   WebhookBridge.State.cs        state persistence and restart recovery
//   WebhookBridge.Logging.cs      output window, log files, fill-slippage CSV
//
// Why partial classes instead of separate collaborating classes
//   Order submission, account access and chart drawing are instance members of NinjaTrader's
//   Strategy base class and must be called from the strategy. Splitting by file keeps each
//   concern readable without threading a strategy reference through every helper. Logic with
//   no platform dependency (sizing, leg split, price maths, payload parsing, INI parsing) does
//   live in separate classes under AddOns/, where it is unit-tested outside NinjaTrader.
//
// Threading
//   Webhooks arrive on thread-pool threads. Order and execution callbacks arrive on
//   NinjaTrader's threads. The entry order and chart drawing are marshalled to the chart
//   dispatcher; exit brackets and stop moves are submitted from the execution callback itself.
//

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Indicators;   // ATR, for the stop/target fallback
using NinjaTrader.NinjaScript.AddOns;

namespace NinjaTrader.NinjaScript.Strategies
{
    /// <summary>
    /// Which drawdown rule the risk guard enforces. Proprietary-firm accounts trail their
    /// maximum drawdown either continuously (Intraday) or from end-of-day balances (EOD).
    /// Disabled turns the guard off, for simulation accounts.
    /// </summary>
    public enum RiskAccountType  { Disabled, Intraday, EOD }

    /// <summary>Auto places orders immediately; Semi shows a confirmation dialog first.</summary>
    public enum TradeModeType    { Auto, Semi }

    /// <summary>
    /// Receives TradingView webhook signals and executes them as bracketed futures orders.
    /// See the file header for the signal flow and how the partial-class files divide the work.
    /// </summary>
    public partial class WebhookBridge : Strategy
    {
        // ── Per-instance properties ──────────────────────────────────────────────
        // Besides the account itself, only three things are set per instance in the NinjaTrader
        // strategy dialog. Everything else lives in the shared config file, so it is edited once
        // for all instances.

        /// <summary>Auto places the order as soon as a signal passes the gates; Semi asks first.</summary>
        [NinjaScriptProperty]
        public TradeModeType TradeMode { get; set; }

        /// <summary>Selects the drawdown rule the risk guard enforces for this account.</summary>
        [NinjaScriptProperty]
        public RiskAccountType AccountType { get; set; }

        /// <summary>The source tag this instance accepts. Payloads carrying any other tag are ignored,
        /// which lets several signal sources share one tunnel without triggering each other's trades.</summary>
        [NinjaScriptProperty]
        [TypeConverter(typeof(BridgeSignalSourceConverter))]
        public string SignalSource { get; set; }

        // Auto-filled from the strategy's Account dropdown at DataLoaded — not a user-entry field
        private string ExpectedAccount = string.Empty;

        // Short sanitized account name, used in log and state file names and in order/OCO names
        // so that instances trading different accounts on one machine do not collide.
        private string _instanceTag  = "default";

        // ── Shared settings (built-in defaults; overridden by the config file at startup) ──
        // Field names match their config-file keys, hence PascalCase.
        private string WebhookSecret          = string.Empty;
        private bool   ContrarianMode         = false;   // true = trade the opposite side of every signal
        private double MaxDollarRisk          = 200;
        private int    MaxContracts           = 10;
        private int    MinSlTicks             = 13;
        // Target distance per leg, as a multiple of the stop distance. Applies only when the payload
        // does not supply both sl and tp; a payload with explicit prices gets one shared target.
        private double Tp1RR                  = 1.20;
        private double Tp2RR                  = 1.50;
        private double Tp3RR                  = 1.75;
        private double AccountStartingBalance = 50000;
        private double MaxDrawdown            = 2000;
        private double DrawdownSafetyBuffer   = 375;
        private bool   EnableProfitLock       = true;
        private double ProfitTarget           = 3000;
        private double DailyLossLimit         = 1000;
        private int    SlBufferTicks          = 0;   // extra ticks beyond SL (moves SL further from entry); not applied to payload-supplied prices
        private int    TpBufferTicks          = 0;   // ticks shy of TP (moves TP closer to entry); not applied to payload-supplied prices
        private int    MinQtyForScaleOut              = 3;     // fewer contracts than this are not scaled out (see AllowSingleLeg)
        private bool   EnableBreakevenStop            = false;
        // Parsed and reported at startup but not acted on: the AutoOCO path leaves a single-leg
        // trade's stop where it is. Kept so the setting can be wired in without a config change.
        private double SingleTpSlToBEAtXPctToTp1     = 20;
        private int    ScaleOutSlToBEOffsetTicks      = 5;     // ticks beyond entry, on the profitable side, for the breakeven stop after TP1 fills
        private double ScaleOutTp3SlAfterTp2HitsPct  = 50;    // % of entry→TP3 distance for TP3's stop after TP2 fills

        // Only "WaitForFull" is implemented (brackets go out after the entry is completely filled).
        // Any other value blocks order placement.
        private string EntryFillPolicy    = "WaitForFull";
        private string ScaleOutSplitStr   = "8:4:3";
        private bool   AllowSingleLeg     = true;   // false = skip trades too small to scale out instead of placing them as one leg

        // ── Trend filter (config keys Auto* / Semi* — no per-instance setup needed) ──
        // Auto mode reads Auto* keys; semi-auto reads Semi* keys.
        private bool AutoBlockEntrySignalsWhenTrendRanging = false;
        private bool AutoBlockWeakTrend                    = false;
        private bool AutoBlockCounterTrend                 = false;
        private bool SemiBlockEntrySignalsWhenTrendRanging = false;
        private bool SemiBlockWeakTrend                    = false;
        private bool SemiBlockCounterTrend                 = false;

        // ── Session filter — US Eastern windows, each toggled by a bool ───────────────────
        // Equity window times can be overridden in the config file; oil window times are fixed
        // (see CheckSessionFilter).
        private bool IgnoreSessionFilters = false;  // true = allow signals at any hour, bypasses all windows below
        // Equity index (MNQ, MES, MYM, M2K): 3 windows — enable/disable toggles
        private bool EquityAsia        = true;   // 18:00 – 00:00 ET
        private bool EquityLondonNY    = true;   // 00:00 – 09:30 ET
        private bool EquityNYAfternoon = true;   // 09:30 – 16:45 ET
        // Equity window start/end times
        private TimeSpan EquityAsiaStart        = new TimeSpan(18,  0, 0);
        private TimeSpan EquityAsiaEnd          = new TimeSpan( 0,  0, 0);
        private TimeSpan EquityLondonNYStart    = new TimeSpan( 0,  0, 0);
        private TimeSpan EquityLondonNYEnd      = new TimeSpan( 9, 30, 0);
        private TimeSpan EquityNYAfternoonStart = new TimeSpan( 9, 30, 0);
        private TimeSpan EquityNYAfternoonEnd   = new TimeSpan(16, 45, 0);
        // Oil (MCL): 3 windows
        private bool OilLondon        = true;    // 03:00 – 05:00 ET
        private bool OilNYMorning     = true;    // 06:00 – 11:30 ET
        private bool OilNYAfternoon   = true;    // 13:00 – 16:00 ET

        // ── Private state ────────────────────────────────────────────────────────

        private volatile bool _armed              = true;   // disarm blocks new entries
        private bool?         _tradeModeOverride = null;   // set by the "mode" command: true = Auto, false = Semi, null = use the TradeMode property
        private bool          _redrawDone         = false;  // first real-time bar guard

        // Point-of-interest (POI) annotation: a price level and trend label sent by the signal source
        // and drawn on the chart. Persisted so the drawing survives a chart reload.
        private double _poiPrice    = 0;
        private bool   _poiUp       = true;
        private string _poiTrend    = "";

        /// <summary>Lifecycle of one scale-out leg. See WebhookBridge.OrderEvents.cs for the transitions.</summary>
        private enum AutoLegState
        {
            PendingInitialSubmit, Working, MovePending, ClosedByTarget, ClosedByStop, Error
        }
        /// <summary>One scale-out slice of a trade: its quantity, its own target and stop orders, the OCO
        /// id that links them, and how much of each has filled. Order names are fixed per leg so the
        /// orders can be found again after a restart.</summary>
        private class AutoLeg
        {
            public int          Index;
            public int          Qty;
            public double       TpPrice;
            public double       InitialStopPrice;   // kept for the state file and diagnostics; not read by the order logic
            public double       StopPrice;
            public string       OcoId;
            public string       TpOrderName;
            public string       StopOrderName;
            public Order        TpOrder;
            public Order        StopOrder;
            public int          TargetFilledQty;
            public int          StopFilledQty;
            public AutoLegState State;
        }
        /// <summary>One complete trade: the entry (intended price against actual fill) and its legs.
        /// Everything here except the live Order references is written to the state file by SaveState.</summary>
        private class AutoShot
        {
            public bool          IsBuy;
            public string        Side;
            public string        Source;
            public string        NtInstrument;
            public double        EntryIntended;
            public double        EntryAvgPrice;
            public double        EntryFillValueSum;
            public int           EntryFilledQty;
            public int           TotalQty;
            public double        PointValue;
            public double        InitialSl;
            public double        InitialTp;
            public bool          UsePayloadExitPrices;
            public Order         EntryOrder;     // latest entry order reference, for diagnostics; not read by the order logic
            public List<AutoLeg> Legs;
            public bool          T1Handled;
            public bool          T2Handled;
        }
        // The active AutoOCO trade. Null when no trade is active.
        private AutoShot _autoShot           = null;
        // true = state cannot be trusted (rejected bracket, overfill, exception in the fill handler,
        // failed restart recovery). Blocks new entries until ResetAutoShot clears it.
        private bool     _autoRecoveryBlocked = false;
        // set when a trade was rebuilt from the state file and still needs RecoverAutoShot to
        // re-attach its live orders
        private bool     _pendingAutoRecovery = false;

        // ATR fallback: when the payload has sl=0 or tp=0, both are replaced by ATR-based levels.
        // The stop distance sizes the trade; the placed targets then come from Tp1RR..Tp3RR, and the
        // ATR target is only what the dialog displays.
        private int    _atrFallbackPeriod = 14;
        private double _atrFallbackSlMult = 1.5;
        private double _atrFallbackTpMult = 3.0;
        private double _currentAtr        = 0;   // updated each bar close; read on webhook (thread-pool) threads

        // Risk guard state — updated on OnBarUpdate (Realtime), read on webhook (thread-pool) threads
        private double   _peakNetLiq     = 0;     // Intraday: trailing peak
        private double   _eodStartNetLiq = 0;     // EOD: session-start snapshot
        private DateTime _eodSessionDate = DateTime.MinValue;  // ET date of last EOD snapshot

        /// <summary>Per-account state file used for restart recovery, kept in the user's temp folder.</summary>
        private string StateFilePath =>
            Path.Combine(Path.GetTempPath(), string.Format("WebhookBridge_{0}.state", _instanceTag));

        // File locations are resolved from NinjaTrader's user data folder (normally
        // Documents\NinjaTrader 8) through the platform API, so no machine-specific path is
        // compiled in. The config file name is historical.
        private static readonly string CustomDir      = Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "bin", "Custom");
        private static readonly string ConfigFilePath = Path.Combine(CustomDir, "LgCctStrategyConfig.ini");
        private static readonly string DefaultLogDir  = Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "log", "WebhookBridge");
        // Log folder. Defaults to the platform log folder; the LogDirectory config key overrides it.
        private string LogDir = DefaultLogDir;
        private static readonly TimeZoneInfo EasternZone =
            TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        private readonly object _logFileLock = new object();
        private readonly object _fillCsvLock = new object();
        /// <summary>Daily log file, one per account.</summary>
        private string LogFilePath =>
            Path.Combine(LogDir, string.Format("WebhookBridge_{0}_{1:yyyyMMdd}.log", _instanceTag, DateTime.Now));
        /// <summary>Daily entry-fill CSV, shared by every instance.</summary>
        private string EntryFillCsvPath =>
            Path.Combine(LogDir, string.Format("WebhookBridge_EntryFills_{0:yyyyMMdd}.csv", DateTime.Now));

        /// <summary>This chart's instrument root (for example "MNQ"); the key the router delivers payloads by.</summary>
        internal string InstrumentRoot =>
            Instrument?.MasterInstrument?.Name.TrimStart('@') ?? string.Empty;

        /// <summary>
        /// NinjaTrader lifecycle hook. SetDefaults declares the strategy as unmanaged (the bridge
        /// submits and tracks every order itself); DataLoaded loads the shared config and registers
        /// this instance with the in-process <see cref="BridgeRouter"/>; Realtime rebuilds any trade
        /// that was in flight when the strategy last stopped; Terminated deregisters.
        /// </summary>
        /// <remarks>
        /// The DataLoaded and Realtime transitions are wrapped in try/catch because an exception
        /// escaping OnStateChange disables the strategy silently, which is the worst failure mode
        /// for a trade executor.
        /// </remarks>
        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description   = "Receives TradingView webhook alerts and places bracketed NinjaTrader orders";
                Name          = "LG Bridge";
                Calculate     = Calculate.OnBarClose;
                TradeMode     = TradeModeType.Semi;        // Semi shows dialog; Auto places immediately
                AccountType   = RiskAccountType.EOD;       // Intraday for intraday accounts; Disabled for Sim
                SignalSource  = "";                         // Must be set in strategy properties before use
                IsOverlay     = true;
                IsUnmanaged   = true;
                StartBehavior = StartBehavior.ImmediatelySubmit;
            }
            else if (State == State.DataLoaded)
            {
                try
                {
                    // Auto-fill ExpectedAccount from the Account dropdown — no manual text entry needed
                    if (Account != null && !string.IsNullOrEmpty(Account.Name))
                        ExpectedAccount = Account.Name;

                    // Build a short sanitized tag from the account name for file paths and OCO IDs
                    _instanceTag = string.IsNullOrEmpty(ExpectedAccount)
                        ? "default"
                        : Regex.Replace(ExpectedAccount, @"[^\w\-]", "_");
                    if (_instanceTag.Length > 20) _instanceTag = _instanceTag.Substring(0, 20);   // cap the tag so order and file names stay short

                    LoadSharedConfig();
                    BridgeRouter.Register(this);
                }
                catch (Exception ex)
                {
                    string msg = "[WebhookBridge][FATAL] OnStateChange DataLoaded: " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace;
                    Print(msg);
                    try { Log(msg); } catch { }
                }
            }
            else if (State == State.Realtime)
            {
                try
                {
                    // Rebuild _autoShot from the state file and reattach live orders
                    // before any realtime events arrive. Account.Orders is available at this point.
                    RestoreAutoShotFromState();
                    if (_pendingAutoRecovery && _autoShot != null)
                    {
                        _pendingAutoRecovery = false;
                        RecoverAutoShot();
                    }
                }
                catch (Exception ex)
                {
                    string msg = "[WebhookBridge][FATAL] OnStateChange Realtime: " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace;
                    Print(msg);
                    try { Log(msg); } catch { }
                }
            }
            else if (State == State.Terminated)
            {
                BridgeRouter.Deregister(this);
            }
        }

        /// <summary>
        /// Runs once per bar close. The bridge is event-driven by HTTP, so this only does
        /// housekeeping: redraw chart annotations after a reload, refresh the risk-guard
        /// snapshots, and keep the ATR value used when a payload arrives without SL/TP prices.
        /// </summary>
        protected override void OnBarUpdate()
        {
            if (!_redrawDone && State == State.Realtime)
            {
                _redrawDone = true;
                RedrawFromState();
            }

            if (AccountType != RiskAccountType.Disabled && State == State.Realtime)
                UpdateRiskGuardState();

            // Keep ATR current for SL/TP fallback when payload sl=0/tp=0
            _currentAtr = ATR(_atrFallbackPeriod)[0];
        }
    }
}
