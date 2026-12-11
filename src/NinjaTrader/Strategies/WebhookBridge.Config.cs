//
// WebhookBridge.Config.cs — shared INI configuration for every bridge instance.
//
// One file configures all instances; [SYMBOL] sections override the global values for a
// single instrument. Reloaded each time the strategy is enabled.
//

using System;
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
                if (cfg.ContainsKey("WebhookSecret"))          WebhookSecret = cfg["WebhookSecret"];
                if (cfg.ContainsKey("LogDirectory") && !string.IsNullOrWhiteSpace(cfg["LogDirectory"])) LogDir = cfg["LogDirectory"];
                if (cfg.ContainsKey("AtrFallbackPeriod"))      int.TryParse(cfg["AtrFallbackPeriod"],       out _atrFallbackPeriod);
                if (cfg.ContainsKey("AtrFallbackSlMult"))      double.TryParse(cfg["AtrFallbackSlMult"], NumberStyles.Float, CultureInfo.InvariantCulture,    out _atrFallbackSlMult);
                if (cfg.ContainsKey("AtrFallbackTpMult"))      double.TryParse(cfg["AtrFallbackTpMult"], NumberStyles.Float, CultureInfo.InvariantCulture,    out _atrFallbackTpMult);
                if (cfg.ContainsKey("MaxDollarRisk"))          double.TryParse(cfg["MaxDollarRisk"], NumberStyles.Float, CultureInfo.InvariantCulture,         out MaxDollarRisk);
                if (cfg.ContainsKey("MaxContracts"))           int.TryParse(cfg["MaxContracts"],             out MaxContracts);
                if (cfg.ContainsKey("MinSlTicks"))             int.TryParse(cfg["MinSlTicks"],               out MinSlTicks);
                if (cfg.ContainsKey("Tp1RR"))                  double.TryParse(cfg["Tp1RR"], NumberStyles.Float, CultureInfo.InvariantCulture,                 out Tp1RR);
                if (cfg.ContainsKey("Tp2RR"))                  double.TryParse(cfg["Tp2RR"], NumberStyles.Float, CultureInfo.InvariantCulture,                 out Tp2RR);
                if (cfg.ContainsKey("Tp3RR"))                  double.TryParse(cfg["Tp3RR"], NumberStyles.Float, CultureInfo.InvariantCulture,                 out Tp3RR);
                if (cfg.ContainsKey("AccountStartingBalance")) double.TryParse(cfg["AccountStartingBalance"], NumberStyles.Float, CultureInfo.InvariantCulture,out AccountStartingBalance);
                if (cfg.ContainsKey("MaxDrawdown"))            double.TryParse(cfg["MaxDrawdown"], NumberStyles.Float, CultureInfo.InvariantCulture,           out MaxDrawdown);
                if (cfg.ContainsKey("DrawdownSafetyBuffer"))   double.TryParse(cfg["DrawdownSafetyBuffer"], NumberStyles.Float, CultureInfo.InvariantCulture,  out DrawdownSafetyBuffer);
                if (cfg.ContainsKey("EnableProfitLock"))       bool.TryParse(cfg["EnableProfitLock"],        out EnableProfitLock);
                if (cfg.ContainsKey("ProfitTarget"))           double.TryParse(cfg["ProfitTarget"], NumberStyles.Float, CultureInfo.InvariantCulture,          out ProfitTarget);
                if (cfg.ContainsKey("DailyLossLimit"))         double.TryParse(cfg["DailyLossLimit"], NumberStyles.Float, CultureInfo.InvariantCulture,        out DailyLossLimit);
                if (cfg.ContainsKey("SlBufferTicks"))          int.TryParse(cfg["SlBufferTicks"],            out SlBufferTicks);
                if (cfg.ContainsKey("TpBufferTicks"))          int.TryParse(cfg["TpBufferTicks"],            out TpBufferTicks);
                if (cfg.ContainsKey("MinQtyForScaleOut"))              int.TryParse(cfg["MinQtyForScaleOut"],                out MinQtyForScaleOut);
                if (cfg.ContainsKey("ContrarianMode"))                 bool.TryParse(cfg["ContrarianMode"],                 out ContrarianMode);
                if (cfg.ContainsKey("EnableBreakevenStop"))            bool.TryParse(cfg["EnableBreakevenStop"],            out EnableBreakevenStop);
                if (cfg.ContainsKey("SingleTpSlToBEAtXPctToTp1"))     double.TryParse(cfg["SingleTpSlToBEAtXPctToTp1"], NumberStyles.Float, CultureInfo.InvariantCulture,    out SingleTpSlToBEAtXPctToTp1);
                if (cfg.ContainsKey("ScaleOutSlToBEOffsetTicks"))      int.TryParse(cfg["ScaleOutSlToBEOffsetTicks"],        out ScaleOutSlToBEOffsetTicks);
                if (cfg.ContainsKey("ScaleOutTp3SlAfterTp2HitsPct"))  double.TryParse(cfg["ScaleOutTp3SlAfterTp2HitsPct"], NumberStyles.Float, CultureInfo.InvariantCulture, out ScaleOutTp3SlAfterTp2HitsPct);
                if (cfg.ContainsKey("EntryFillPolicy"))        EntryFillPolicy = cfg["EntryFillPolicy"];
                if (cfg.ContainsKey("ScaleOutSplit"))          ScaleOutSplitStr = cfg["ScaleOutSplit"];
                if (cfg.ContainsKey("AllowSingleLeg"))         bool.TryParse(cfg["AllowSingleLeg"],          out AllowSingleLeg);
                if (cfg.ContainsKey("IgnoreSessionFilters"))    bool.TryParse(cfg["IgnoreSessionFilters"],     out IgnoreSessionFilters);
                if (cfg.ContainsKey("AutoBlockEntrySignalsWhenTrendRanging"))  bool.TryParse(cfg["AutoBlockEntrySignalsWhenTrendRanging"],  out AutoBlockEntrySignalsWhenTrendRanging);
                if (cfg.ContainsKey("EquityAsia"))              bool.TryParse(cfg["EquityAsia"],               out EquityAsia);
                if (cfg.ContainsKey("EquityLondonNY"))         bool.TryParse(cfg["EquityLondonNY"],          out EquityLondonNY);
                if (cfg.ContainsKey("EquityNYAfternoon"))      bool.TryParse(cfg["EquityNYAfternoon"],       out EquityNYAfternoon);
                if (cfg.ContainsKey("EquityAsiaStart"))        TimeSpan.TryParse(cfg["EquityAsiaStart"],        out EquityAsiaStart);
                if (cfg.ContainsKey("EquityAsiaEnd"))          TimeSpan.TryParse(cfg["EquityAsiaEnd"],          out EquityAsiaEnd);
                if (cfg.ContainsKey("EquityLondonNYStart"))    TimeSpan.TryParse(cfg["EquityLondonNYStart"],    out EquityLondonNYStart);
                if (cfg.ContainsKey("EquityLondonNYEnd"))      TimeSpan.TryParse(cfg["EquityLondonNYEnd"],      out EquityLondonNYEnd);
                if (cfg.ContainsKey("EquityNYAfternoonStart")) TimeSpan.TryParse(cfg["EquityNYAfternoonStart"], out EquityNYAfternoonStart);
                if (cfg.ContainsKey("EquityNYAfternoonEnd"))   TimeSpan.TryParse(cfg["EquityNYAfternoonEnd"],   out EquityNYAfternoonEnd);
                if (cfg.ContainsKey("OilLondon"))              bool.TryParse(cfg["OilLondon"],               out OilLondon);
                if (cfg.ContainsKey("OilNYMorning"))           bool.TryParse(cfg["OilNYMorning"],            out OilNYMorning);
                if (cfg.ContainsKey("OilNYAfternoon"))         bool.TryParse(cfg["OilNYAfternoon"],          out OilNYAfternoon);
                if (cfg.ContainsKey("AutoBlockWeakTrend"))     bool.TryParse(cfg["AutoBlockWeakTrend"],      out AutoBlockWeakTrend);
                if (cfg.ContainsKey("AutoBlockCounterTrend"))  bool.TryParse(cfg["AutoBlockCounterTrend"],   out AutoBlockCounterTrend);
                if (cfg.ContainsKey("SemiBlockEntrySignalsWhenTrendRanging"))  bool.TryParse(cfg["SemiBlockEntrySignalsWhenTrendRanging"],  out SemiBlockEntrySignalsWhenTrendRanging);
                if (cfg.ContainsKey("SemiBlockWeakTrend"))     bool.TryParse(cfg["SemiBlockWeakTrend"],      out SemiBlockWeakTrend);
                if (cfg.ContainsKey("SemiBlockCounterTrend"))  bool.TryParse(cfg["SemiBlockCounterTrend"],   out SemiBlockCounterTrend);

                Print(string.Format("[WebhookBridge] Config loaded from {0}", ConfigFilePath));
                Print(string.Format("[WebhookBridge]   MaxDollarRisk={0}  MaxDrawdown={1}  DailyLossLimit={2}  ProfitTarget={3}",
                    MaxDollarRisk, MaxDrawdown, DailyLossLimit, ProfitTarget));
                Print(string.Format("[WebhookBridge]   EnableBreakevenStop={0}  SingleTpSlToBEAtXPctToTp1={1}  ScaleOutTp3SlAfterTp2HitsPct={2}",
                    EnableBreakevenStop, SingleTpSlToBEAtXPctToTp1, ScaleOutTp3SlAfterTp2HitsPct));
                Print(string.Format("[WebhookBridge]   ScaleOutSplit={0}  EntryFillPolicy={1}",
                    ScaleOutSplitStr, EntryFillPolicy));
                Print(string.Format("[WebhookBridge]   TP R:R={0}/{1}/{2}  MaxContracts={3}  MinSlTicks={4}  SlBufferTicks={5}  TpBufferTicks={6}  (instrument={7})",
                    Tp1RR, Tp2RR, Tp3RR, MaxContracts, MinSlTicks, SlBufferTicks, TpBufferTicks, symName));
            }
            catch (Exception ex)
            {
                Print("[WebhookBridge] LoadSharedConfig error: " + ex.Message);
            }
        }
    }
}
