//
// WebhookBridge.Logging.cs — output window, daily log files, the entry-fill CSV, log purge
// and the start-up account report.
//

using System;
using System.Globalization;
using System.IO;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class WebhookBridge
    {
        /// <summary>
        /// Writes a timestamped line to the NinjaScript Output window and to a per-account daily
        /// log file. File errors are swallowed on purpose: logging must never be able to take
        /// down a strategy that is managing live orders.
        /// </summary>
        private void Log(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
            Print(line);
            try
            {
                lock (_logFileLock)
                {
                    Directory.CreateDirectory(LogDir);
                    File.AppendAllText(LogFilePath, DateTime.Now.ToString("yyyy-MM-dd ") + line + Environment.NewLine);
                }
            }
            catch { /* never let file I/O crash the strategy */ }
        }

        /// <summary>Escapes one value for CSV output (RFC 4180 quoting).</summary>
        private static string Csv(string value)
        {
            if (value == null) value = "";
            if (value.Contains("\"")) value = value.Replace("\"", "\"\"");
            return (value.Contains(",") || value.Contains("\"") || value.Contains("\n") || value.Contains("\r"))
                ? "\"" + value + "\""
                : value;
        }

        /// <summary>Formats a number for CSV with the invariant culture and up to four decimals.</summary>
        private static string F(double value)
        {
            return value.ToString("0.####", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Appends one row per completed entry to a daily CSV recording intended price against
        /// average fill. The file is the raw data for slippage analysis: how far, and in which
        /// direction, real fills drift from the price the signal was computed at.
        /// </summary>
        private void LogEntryFillCsv(AutoShot shot, DateTime executionTime)
        {
            try
            {
                if (shot == null) return;

                double deltaPoints = shot.EntryAvgPrice - shot.EntryIntended;
                double deltaTicks = TickSize > 0 ? deltaPoints / TickSize : 0;
                double adverseTicks = shot.IsBuy ? deltaTicks : -deltaTicks;   // positive = filled worse than intended
                string source = string.IsNullOrEmpty(shot.Source) ? SignalSource : shot.Source;
                string ntInstrument = string.IsNullOrEmpty(shot.NtInstrument)
                    ? (Instrument?.FullName ?? InstrumentRoot)
                    : shot.NtInstrument;

                lock (_fillCsvLock)
                {
                    Directory.CreateDirectory(LogDir);
                    bool writeHeader = !File.Exists(EntryFillCsvPath);
                    using (var sw = new StreamWriter(EntryFillCsvPath, true))
                    {
                        if (writeHeader)
                        {
                            sw.WriteLine("logged_at,execution_time,account,instance,instrument_root,nt_instrument,source,side,qty,intended_entry,avg_fill,delta_points,delta_ticks,adverse_ticks,tick_size,point_value");
                        }
                        sw.WriteLine(string.Join(",", new[]
                        {
                            Csv(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")),
                            Csv(executionTime.ToString("yyyy-MM-dd HH:mm:ss")),
                            Csv(ExpectedAccount),
                            Csv(_instanceTag),
                            Csv(InstrumentRoot),
                            Csv(ntInstrument),
                            Csv(source),
                            Csv(shot.Side),
                            shot.TotalQty.ToString(CultureInfo.InvariantCulture),
                            F(shot.EntryIntended),
                            F(shot.EntryAvgPrice),
                            F(deltaPoints),
                            F(deltaTicks),
                            F(adverseTicks),
                            F(TickSize),
                            F(shot.PointValue)
                        }));
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[WebhookBridge/FillCsv] WARNING: could not write entry fill row: " + ex.Message);
            }
        }

        /// <summary>Deletes bridge log files older than 15 days. Best effort; failures are ignored.</summary>
        private void PurgeOldLogs()
        {
            try
            {
                if (!Directory.Exists(LogDir)) return;
                var cutoff = DateTime.Now.AddDays(-15);
                foreach (var f in Directory.GetFiles(LogDir, "WebhookBridge_*.log"))
                    if (File.GetLastWriteTime(f) < cutoff)
                        File.Delete(f);
            }
            catch { /* best effort */ }
        }

        /// <summary>
        /// Logs the account figures the risk guard depends on, at startup, so a mismatch between
        /// what NinjaTrader reports and what the broker shows is visible before any trade.
        /// </summary>
        private void LogAccountStatus()
        {
            try
            {
                var acct = GetGuardAccount();
                if (acct == null) { Log("[AccountStatus] No account found"); return; }

                double netLiq      = acct.Get(AccountItem.NetLiquidation,       Currency.UsDollar);
                double realized    = acct.Get(AccountItem.RealizedProfitLoss,   Currency.UsDollar);
                double unrealized  = acct.Get(AccountItem.UnrealizedProfitLoss, Currency.UsDollar);
                double excessIntra = acct.Get(AccountItem.ExcessIntradayMargin, Currency.UsDollar);
                double cashValue   = acct.Get(AccountItem.CashValue,            Currency.UsDollar);

                // Order follows the columns of the platform's Accounts tab, for side-by-side checking.
                Log(string.Format("[AccountStatus] Account: {0}", acct.Name));
                Log(string.Format("[AccountStatus]   Excess Intraday Margin : {0,12:C}", excessIntra));
                Log(string.Format("[AccountStatus]   Net Liquidation        : {0,12:C}", netLiq));
                Log(string.Format("[AccountStatus]   Realized P&L           : {0,12:C}", realized));
                Log(string.Format("[AccountStatus]   Unrealized P&L         : {0,12:C}", unrealized));
                Log(string.Format("[AccountStatus]   Total P&L              : {0,12:C}", realized + unrealized));
                Log(string.Format("[AccountStatus]   Cash Value             : {0,12:C}", cashValue));
                try
                {
                    double tmd = acct.Get(AccountItem.TrailingMaxDrawdown, Currency.UsDollar);
                    Log(string.Format("[AccountStatus]   Trailing Max Drawdown  : {0,12:C}", tmd));
                }
                catch (Exception tmdEx)
                {
                    Log("[AccountStatus]   Trailing Max Drawdown  :  (not available via AccountItem: " + tmdEx.Message + ")");
                }
            }
            catch (Exception ex)
            {
                Log("[AccountStatus] Error: " + ex.Message);
            }
        }
    }
}
