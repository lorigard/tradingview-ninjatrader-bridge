//
// WebhookBridge.Config.cs — shared INI configuration for every bridge instance.
//
// One file configures all instances; [SYMBOL] sections override the global values for a
// single instrument. Reloaded each time the strategy is enabled.
//

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.AddOns;

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class WebhookBridge
    {
        /// <summary>
        /// Loads settings from the shared INI file. Values in a <c>[SYMBOL]</c> section matching
        /// this chart's instrument override the global values, so one file configures every
        /// instance and per-instrument tuning stays in one place.
        /// </summary>
        /// <remarks>
        /// Settings live in a file rather than in the alert or in per-instance strategy properties.
        /// TradingView freezes an alert's inputs when the alert is created, so anything configured
        /// on the Pine side would need every alert deleted and recreated to change; strategy
        /// properties would have to be edited on every instance. A file needs one edit and a
        /// disable/enable. A missing key keeps its built-in default; a value that cannot be parsed
        /// resets the setting to zero or false. Decimal values use a '.' separator whatever the
        /// machine's regional settings, so the same file reads the same everywhere.
        /// </remarks>
        private void LoadSharedConfig()
        {
            try
            {
                if (!File.Exists(ConfigFilePath))
                {
                    Print(string.Format("[WebhookBridge] Config file not found ({0}) -- using built-in defaults", ConfigFilePath));
                    return;
                }
                string symName = Instrument != null ? Instrument.MasterInstrument.Name : string.Empty;
                var cfg = BridgeIniFile.Parse(File.ReadAllLines(ConfigFilePath), symName);
                ReadString(cfg, "WebhookSecret", ref WebhookSecret);
                string logDir = null;
                ReadString(cfg, "LogDirectory", ref logDir);
                if (!string.IsNullOrWhiteSpace(logDir)) LogDir = logDir;
                ReadInt(cfg, "AtrFallbackPeriod", ref _atrFallbackPeriod);
                ReadDouble(cfg, "AtrFallbackSlMult", ref _atrFallbackSlMult);
                ReadDouble(cfg, "AtrFallbackTpMult", ref _atrFallbackTpMult);
                ReadDouble(cfg, "MaxDollarRisk", ref MaxDollarRisk);
                ReadInt(cfg, "MaxContracts", ref MaxContracts);
                ReadInt(cfg, "MinSlTicks", ref MinSlTicks);
                ReadDouble(cfg, "Tp1RR", ref Tp1RR);
                ReadDouble(cfg, "Tp2RR", ref Tp2RR);
                ReadDouble(cfg, "Tp3RR", ref Tp3RR);
                ReadDouble(cfg, "AccountStartingBalance", ref AccountStartingBalance);
                ReadDouble(cfg, "MaxDrawdown", ref MaxDrawdown);
                ReadDouble(cfg, "DrawdownSafetyBuffer", ref DrawdownSafetyBuffer);
                ReadBool(cfg, "EnableProfitLock", ref EnableProfitLock);
                ReadDouble(cfg, "ProfitTarget", ref ProfitTarget);
                ReadDouble(cfg, "DailyLossLimit", ref DailyLossLimit);
                ReadInt(cfg, "SlBufferTicks", ref SlBufferTicks);
                ReadInt(cfg, "TpBufferTicks", ref TpBufferTicks);
                ReadInt(cfg, "MinQtyForScaleOut", ref MinQtyForScaleOut);
                ReadBool(cfg, "ContrarianMode", ref ContrarianMode);
                ReadBool(cfg, "EnableBreakevenStop", ref EnableBreakevenStop);
                ReadDouble(cfg, "SingleTpSlToBEAtXPctToTp1", ref SingleTpSlToBEAtXPctToTp1);
                ReadInt(cfg, "ScaleOutSlToBEOffsetTicks", ref ScaleOutSlToBEOffsetTicks);
                ReadDouble(cfg, "ScaleOutTp3SlAfterTp2HitsPct", ref ScaleOutTp3SlAfterTp2HitsPct);
                ReadString(cfg, "EntryFillPolicy", ref EntryFillPolicy);
                ReadString(cfg, "ScaleOutSplit", ref ScaleOutSplitStr);
                ReadBool(cfg, "AllowSingleLeg", ref AllowSingleLeg);
                ReadBool(cfg, "IgnoreSessionFilters", ref IgnoreSessionFilters);
                ReadBool(cfg, "AutoBlockEntrySignalsWhenTrendRanging", ref AutoBlockEntrySignalsWhenTrendRanging);
                ReadBool(cfg, "EquityAsia", ref EquityAsia);
                ReadBool(cfg, "EquityLondonNY", ref EquityLondonNY);
                ReadBool(cfg, "EquityNYAfternoon", ref EquityNYAfternoon);
                ReadTime(cfg, "EquityAsiaStart", ref EquityAsiaStart);
                ReadTime(cfg, "EquityAsiaEnd", ref EquityAsiaEnd);
                ReadTime(cfg, "EquityLondonNYStart", ref EquityLondonNYStart);
                ReadTime(cfg, "EquityLondonNYEnd", ref EquityLondonNYEnd);
                ReadTime(cfg, "EquityNYAfternoonStart", ref EquityNYAfternoonStart);
                ReadTime(cfg, "EquityNYAfternoonEnd", ref EquityNYAfternoonEnd);
                ReadBool(cfg, "OilLondon", ref OilLondon);
                ReadBool(cfg, "OilNYMorning", ref OilNYMorning);
                ReadBool(cfg, "OilNYAfternoon", ref OilNYAfternoon);
                ReadBool(cfg, "AutoBlockWeakTrend", ref AutoBlockWeakTrend);
                ReadBool(cfg, "AutoBlockCounterTrend", ref AutoBlockCounterTrend);
                ReadBool(cfg, "SemiBlockEntrySignalsWhenTrendRanging", ref SemiBlockEntrySignalsWhenTrendRanging);
                ReadBool(cfg, "SemiBlockWeakTrend", ref SemiBlockWeakTrend);
                ReadBool(cfg, "SemiBlockCounterTrend", ref SemiBlockCounterTrend);

                Print(string.Format("[WebhookBridge] Config loaded from {0}", ConfigFilePath));
                Print(string.Format("[WebhookBridge]   MaxDollarRisk={0}  MaxDrawdown={1}  DailyLossLimit={2}  ProfitTarget={3}",
                    MaxDollarRisk, MaxDrawdown, DailyLossLimit, ProfitTarget));
                Print(string.Format("[WebhookBridge]   EnableBreakevenStop={0}  SingleTpSlToBEAtXPctToTp1={1}  ScaleOutTp3SlAfterTp2HitsPct={2}",
                    EnableBreakevenStop, SingleTpSlToBEAtXPctToTp1, ScaleOutTp3SlAfterTp2HitsPct));
                Print(string.Format("[WebhookBridge]   ScaleOutSplit={0}  EntryFillPolicy={1}",
                    ScaleOutSplitStr, EntryFillPolicy));
                Print(string.Format("[WebhookBridge]   TP R:R={0}/{1}/{2}  MaxContracts={3}  MinSlTicks={4}  " +
                                    "SlBufferTicks={5}  TpBufferTicks={6}  (instrument={7})",
                    Tp1RR, Tp2RR, Tp3RR, MaxContracts, MinSlTicks, SlBufferTicks, TpBufferTicks, symName));
            }
            catch (Exception ex)
            {
                Print("[WebhookBridge] LoadSharedConfig error: " + ex.Message);
            }
        }

        // ── Typed readers ────────────────────────────────────────────────────────
        // Each one leaves the field unchanged when the key is absent. A present value that does
        // not parse sets the field to zero, false or 00:00 (TryParse semantics).

        private static void ReadString(Dictionary<string, string> cfg, string key, ref string field)
        {
            string v;
            if (cfg.TryGetValue(key, out v)) field = v;
        }

        private static void ReadInt(Dictionary<string, string> cfg, string key, ref int field)
        {
            string v;
            if (cfg.TryGetValue(key, out v)) int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out field);
        }

        private static void ReadDouble(Dictionary<string, string> cfg, string key, ref double field)
        {
            string v;
            if (cfg.TryGetValue(key, out v)) double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out field);
        }

        private static void ReadBool(Dictionary<string, string> cfg, string key, ref bool field)
        {
            string v;
            if (cfg.TryGetValue(key, out v)) bool.TryParse(v, out field);
        }

        private static void ReadTime(Dictionary<string, string> cfg, string key, ref TimeSpan field)
        {
            string v;
            if (cfg.TryGetValue(key, out v)) TimeSpan.TryParse(v, CultureInfo.InvariantCulture, out field);
        }
    }
}
