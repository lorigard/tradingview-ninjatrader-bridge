//
// BridgeInstrumentMap.cs — TradingView symbol root to NinjaTrader instrument, with contract specs.
//
// Tick size and point value are held here, not read from the platform's instrument object,
// because the lookup happens on the webhook thread, where platform instrument data is not
// reliably available.
//

using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>Static lookup tables keyed by symbol root (for example "MNQ"), case-insensitive.</summary>
    public static class BridgeInstrumentMap
    {
        // Key:   TradingView syminfo.root (case-insensitive)
        // Value: NT8 continuous contract name
        //
        // Using "@" prefix continuous contracts avoids updating on quarterly rollover.
        //
        // If the NT8 Output window logs "No instrument mapping for symbol: XYZ",
        // add the correct mapping here, recompile, and re-enable the strategy.
        private static readonly Dictionary<string, string> Map =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "MNQ", "@MNQ" },
                { "MES", "@MES" },
                { "MCL", "@MCL" },
                { "MYM", "@MYM" },
                { "M2K", "@M2K" },
                { "MBT", "@MBT" },
                { "MGC", "@MGC" },
                { "SIL", "@SIL" },   // Micro Silver Futures
                { "NQ",  "@NQ"  },   // Nasdaq-100
                { "ES",  "@ES"  },   // S&P 500
                { "CL",  "@CL"  },   // Crude Oil
                { "GC",  "@GC"  },   // Gold
            };

        // Dollar value per 1 full point move — used when payload omits "pointvalue"
        // (alertcondition()-based alerts cannot send it). Verify via NT8 Instrument Manager
        // if adding new instruments. Pine's syminfo.pointvalue matches these values.
        private static readonly Dictionary<string, double> PointValues =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                { "MNQ", 2.0   },   // Micro E-mini Nasdaq-100  ($2/pt)
                { "MES", 5.0   },   // Micro E-mini S&P 500     ($5/pt)
                { "MCL", 100.0 },   // Micro Crude Oil WTI      ($100/pt)
                { "MYM", 0.5   },   // Micro E-mini Dow Jones   ($0.50/pt)
                { "M2K", 5.0   },   // Micro E-mini Russell 2000 ($5/pt)
                { "MBT", 0.1   },   // Micro Bitcoin            ($0.10/pt)
                { "MGC", 10.0  },   // Micro Gold               ($10/pt)
                { "SIL", 1000.0},   // Micro Silver             ($1000/pt)
                { "NQ",  20.0  },   // Nasdaq-100               ($20/pt)
                { "ES",  50.0  },   // S&P 500                  ($50/pt)
                { "CL",  1000.0},   // Crude Oil                ($1000/pt)
                { "GC",  100.0 },   // Gold                     ($100/pt)
            };

        // Hardcoded tick sizes — avoids MasterInstrument lookup which isn't reliable
        // from a background thread. Verify via NT8 Instrument Manager if adding new instruments.
        private static readonly Dictionary<string, double> TickSizes =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                { "MNQ", 0.25  },   // Micro E-mini Nasdaq-100
                { "MES", 0.25  },   // Micro E-mini S&P 500
                { "MCL", 0.01  },   // Micro Crude Oil WTI
                { "MYM", 1.0   },   // Micro E-mini Dow Jones
                { "M2K", 0.10  },   // Micro E-mini Russell 2000
                { "MBT", 5.0   },   // Micro Bitcoin
                { "MGC", 0.10  },   // Micro Gold
                { "SIL", 0.005 },   // Micro Silver
                { "NQ",  0.25  },   // Nasdaq-100
                { "ES",  0.25  },   // S&P 500
                { "CL",  0.01  },   // Crude Oil
                { "GC",  0.10  },   // Gold
            };

        /// <summary>Maps a symbol root to the platform's continuous-contract name. False when unmapped.</summary>
        public static bool TryGetNtInstrument(string tvSymbol, out string ntInstrument)
        {
            return Map.TryGetValue(tvSymbol ?? string.Empty, out ntInstrument);
        }

        /// <summary>Minimum price increment. Unknown symbols return 0.01.</summary>
        public static double GetTickSize(string tvSymbol)
        {
            double tick;
            return TickSizes.TryGetValue(tvSymbol ?? string.Empty, out tick) ? tick : 0.01;
        }

        /// <summary>Dollar value of a one-point move per contract, used when the payload does not carry
        /// it. Unknown symbols return 0, which callers must treat as "cannot size from this".</summary>
        public static double GetPointValue(string tvSymbol)
        {
            double pv;
            return PointValues.TryGetValue(tvSymbol ?? string.Empty, out pv) ? pv : 0;
        }
    }
}
