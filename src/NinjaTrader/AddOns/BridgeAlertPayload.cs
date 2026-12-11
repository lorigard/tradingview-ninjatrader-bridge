//
// BridgeAlertPayload.cs — the webhook payload, and the resolved trade built from it.
//
// BridgeAlertPayload  what arrived: fields read straight from the JSON body
// BridgeTradeSignal   what will be traded: instrument, prices, quantity and risk figures
//
// Parsing notes
//   The payload is a flat JSON object with a fixed set of keys, so fields are extracted with
//   regular expressions. NinjaScript is compiled inside the platform with a fixed set of
//   assembly references, and avoiding a JSON library keeps the bridge to plain source files.
//   Two field vocabularies are accepted ("symbol"/"side"/"sl"/"tp" and
//   "ticker"/"action"/"stop_loss"/"take_profit") because some signal sources cannot be edited
//   to match the bridge. Numbers may be bare or quoted. A missing or non-numeric price reads
//   as 0, which the bridge treats as "not supplied".
//

using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>One webhook payload, as sent by a TradingView alert. See the file header for parsing rules.</summary>
    public class BridgeAlertPayload
    {
        /// <summary>"entry" (the default), "poi", "poi_expired", "cmd" or "test".</summary>
        public string Type       { get; set; }
        /// <summary>Instrument root, for example "MNQ" (continuous-contract suffix already stripped).</summary>
        public string Symbol     { get; set; }
        /// <summary>"BUY" or "SELL".</summary>
        public string Side       { get; set; }
        /// <summary>Direction of a point-of-interest annotation: "BUY" or "SELL".</summary>
        public string Direction  { get; set; }
        /// <summary>Trend label supplied by the signal source; drawn on the chart and read by the trend filter.</summary>
        public string Trend      { get; set; }
        /// <summary>Entry price the signal was computed at. The order itself is a market order.</summary>
        public double Entry      { get; set; }
        /// <summary>Stop price; 0 means not supplied.</summary>
        public double Sl         { get; set; }
        /// <summary>Target price; 0 means not supplied.</summary>
        public double Tp         { get; set; }
        /// <summary>Point-of-interest price level to draw; 0 means none.</summary>
        public double Poi        { get; set; }
        /// <summary>Explicit contract count; 0 lets the bridge size the trade from dollar risk.</summary>
        public int    Qty        { get; set; }
        /// <summary>Reward-to-risk ratio as stated by the source; 0 means compute it from the prices.</summary>
        public double Rr         { get; set; }
        /// <summary>Dollar value of one point per contract; 0 means look it up in the instrument table.</summary>
        public double PointValue { get; set; }
        /// <summary>Tag naming the signal source; must equal the receiving instance's Signal Source.</summary>
        public string Source     { get; set; }
        /// <summary>Shared secret, checked against the configured WebhookSecret.</summary>
        public string Secret     { get; set; }
        /// <summary>Command name for "cmd" payloads: "arm", "disarm" or "mode".</summary>
        public string Cmd          { get; set; }
        /// <summary>Command argument; for "mode", "auto" or "semi".</summary>
        public string Value        { get; set; }
        /// <summary>Intended for test signals: when above 0, replaces MaxDollarRisk for position sizing
        /// on this payload. The risk guard still uses the configured value.</summary>
        public double TestMaxRisk  { get; set; }
        /// <summary>True when the signal source has already applied its own session filter, so the
        /// bridge's session filter is skipped.</summary>
        public bool   SessionFiltered { get; set; }

        /// <summary>
        /// Reads one webhook body into a payload. Never throws on missing fields: numeric fields come
        /// back 0 and text fields null, except type (defaults to "entry") and side (anything other
        /// than "SELL" or "SHORT", including a missing value, becomes "BUY").
        /// </summary>
        /// <remarks>
        /// Native format:      {"type":"entry","symbol":"MNQ","side":"BUY","sl":...,"source":"Example_v1",...}
        /// Alternative format: {"ticker":"MES1!","action":"buy","stop_loss":...,"custom1":"Other_v1",...}
        /// Numbers may be quoted: {"entry":"46769"}. Symbols are normalized: "MYM1!" becomes "MYM".
        /// </remarks>
        public static BridgeAlertPayload Parse(string json)
        {
            var p = new BridgeAlertPayload();

            // ── Fields with a single name ─────────────────────────────────────
            p.Type       = GetString(json, "type") ?? "entry";
            p.Direction  = GetString(json, "direction");
            p.Trend      = GetString(json, "trend");
            p.Cmd        = GetString(json, "cmd");
            p.Value      = GetString(json, "value");
            p.Poi        = GetDouble(json, "poi");
            p.Rr         = GetDouble(json, "rr");
            p.PointValue = GetDouble(json, "pointvalue");
            p.Qty        = (int)GetDouble(json, "qty");

            // ── Symbol: "symbol" (native) or "ticker" (third-party) ──────────────
            p.Symbol = NormalizeSymbol(GetString(json, "symbol") ?? GetString(json, "ticker"));

            // ── Side: "side" (native) or "action" (third-party: "buy"/"sell") ────
            string side   = GetString(json, "side") ?? GetString(json, "action") ?? "BUY";
            p.Side = side.ToUpper() == "SELL" || side.ToUpper() == "SHORT" ? "SELL" : "BUY";

            // ── Entry: "entry" (native) or "price" (third-party) ─────────────────
            p.Entry = GetDouble(json, "entry");
            if (p.Entry == 0) p.Entry = GetDouble(json, "price");

            // ── SL/TP: "sl"/"tp" (native) or "stop_loss"/"take_profit" (third-party) ──
            p.Sl = GetDouble(json, "sl");
            if (p.Sl == 0) p.Sl = GetDouble(json, "stop_loss");
            p.Tp = GetDouble(json, "tp");
            if (p.Tp == 0) p.Tp = GetDouble(json, "take_profit");

            // ── Source/Secret: standard fields or custom1/custom2 (third-party) ──
            p.Source      = GetString(json, "source") ?? GetString(json, "custom1");
            p.Secret      = GetString(json, "secret") ?? GetString(json, "custom2");
            p.TestMaxRisk = GetDouble(json, "testMaxRisk");

            string sfStr = GetString(json, "sessionFiltered");
            p.SessionFiltered = string.Equals(sfStr, "true", StringComparison.OrdinalIgnoreCase);

            return p;
        }

        /// <summary>
        /// Returns the body with the value of every secret field ("secret", or "custom2" in the
        /// alternative vocabulary) replaced by asterisks. Used before a body is written to a log.
        /// </summary>
        public static string MaskSecrets(string json)
        {
            if (string.IsNullOrEmpty(json)) return json;
            return Regex.Replace(json, "(\"(?:secret|custom2)\"\\s*:\\s*\")[^\"]*(\")", "$1***$2");
        }

        /// <summary>
        /// Compares a supplied secret with the configured one in constant time: every character of
        /// the expected secret is examined whatever the input, so response timing reveals nothing
        /// about how much of a guess was right. A null on either side never matches.
        /// </summary>
        public static bool SecretMatches(string supplied, string expected)
        {
            if (supplied == null || expected == null) return false;
            int diff = supplied.Length ^ expected.Length;
            for (int i = 0; i < expected.Length; i++)
                diff |= expected[i] ^ (i < supplied.Length ? supplied[i] : 0);
            return diff == 0;
        }

        /// <summary>Returns the quoted string value of <paramref name="key"/>, or null when the key is
        /// absent, empty or not a string.</summary>
        private static string GetString(string json, string key)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>Returns the numeric value of <paramref name="key"/>, accepting a bare or a quoted
        /// number, or 0 when it is absent or not numeric.</summary>
        private static double GetDouble(string json, string key)
        {
            // Match bare number ("key": 123.45) OR quoted number ("key": "123.45").
            // Quoted format is used by alertcondition()-based indicators that cannot emit bare numbers.
            // Unresolved {{plot(...)}} placeholders are non-numeric strings → correctly returns 0.
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"?([0-9.\\-]+)\"?");
            if (!m.Success) return 0;
            double v;
            return double.TryParse(m.Groups[1].Value, NumberStyles.Any,
                                   CultureInfo.InvariantCulture, out v) ? v : 0;
        }

        /// <summary>Reduces a TradingView ticker to its instrument root by dropping the continuous-contract
        /// suffix: "MYM1!" becomes "MYM", "MNQ" stays "MNQ".</summary>
        private static string NormalizeSymbol(string tv)
        {
            if (string.IsNullOrEmpty(tv)) return tv;
            tv = tv.TrimEnd('!');
            tv = Regex.Replace(tv, @"\d+$", "");
            return tv;
        }
    }

    /// <summary>A payload resolved into a concrete trade, ready for the confirmation dialog and order placement.</summary>
    public class BridgeTradeSignal
    {
        /// <summary>Platform instrument name, for example "@MNQ".</summary>
        public string NtInstrument { get; set; }
        /// <summary>"BUY" or "SELL".</summary>
        public string Side         { get; set; }
        /// <summary>Entry price the signal was computed at.</summary>
        public double Entry        { get; set; }
        /// <summary>Stop price, from the payload or the ATR fallback.</summary>
        public double Sl           { get; set; }
        /// <summary>Target price, from the payload or the ATR fallback.</summary>
        public double Tp           { get; set; }
        /// <summary>Contracts to trade, after sizing and the contract cap.</summary>
        public int    Qty          { get; set; }
        /// <summary>Reward-to-risk ratio shown in the dialog.</summary>
        public double Rr           { get; set; }
        /// <summary>Minimum price increment. Informational; the order path uses the chart's tick size.</summary>
        public double TickSize     { get; set; }
        /// <summary>Dollar value of one point per contract.</summary>
        public double PointValue   { get; set; }
        /// <summary>|Entry - Sl| in points. Informational.</summary>
        public double SlPoints     { get; set; }
        /// <summary>|Tp - Entry| in points. Informational.</summary>
        public double TpPoints     { get; set; }
        /// <summary>Stop distance in ticks, for display.</summary>
        public int    SlTicks      { get; set; }
        /// <summary>Target distance in ticks, for display.</summary>
        public int    TpTicks      { get; set; }
        /// <summary>SlPoints x PointValue x Qty.</summary>
        public double DollarRisk   { get; set; }
        /// <summary>TpPoints x PointValue x Qty.</summary>
        public double DollarReward { get; set; }
        /// <summary>Point-of-interest price carried through from the payload. Informational.</summary>
        public double Poi          { get; set; }
        /// <summary>Account the order will be placed on.</summary>
        public string AccountName  { get; set; }
        /// <summary>Source tag of the originating signal.</summary>
        public string Source       { get; set; }
        /// <summary>True when the payload supplied both sl and tp: exits are placed at exactly those
        /// prices (one shared target for all legs, no R multiples, no buffers, no re-anchoring to the fill).</summary>
        public bool   UsePayloadExitPrices { get; set; }
    }
}
