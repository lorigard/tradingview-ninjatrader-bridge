//
// BridgeRouter.cs — the single HTTP entry point shared by every bridge instance.
//
// Why a router
//   NinjaTrader runs one strategy instance per chart and account. Giving each instance its own
//   HttpListener meant one port per instrument per mode, a port table kept in sync by hand in
//   three places, and an external process doing the routing. Instead, the first instance to
//   start opens one listener; every instance registers itself under its instrument, and each
//   payload is fanned out to the instances registered for the payload's symbol.
//
// Entry gate
//   Several instances can watch the same instrument. The gate lets exactly one of them per
//   instrument and account act on an entry signal during the window before the resulting
//   position is visible to the others.
//
// Threading
//   The listener thread only accepts connections; each request is handled on the thread pool.
//   Subscriber lists are guarded by a lock per list and snapshotted before fan-out.
//

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.Strategies;   // WebhookBridge

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>Process-wide webhook listener and per-instrument fan-out. See the file header.</summary>
    internal static class BridgeRouter
    {
        // Loopback-only port the dispatcher forwards to. Must equal dispatcher.ps1's -RouterPort.
        private const int Port = 8765;

        // key = instrument root, value = the instances watching it
        private static readonly ConcurrentDictionary<string, List<WebhookBridge>> _subscribers
            = new ConcurrentDictionary<string, List<WebhookBridge>>(StringComparer.OrdinalIgnoreCase);

        // Entry gate: key = "instrRoot|accountName", value = claim time.
        // TryAdd succeeds only for the first caller; TryRemove releases the slot.
        private static readonly ConcurrentDictionary<string, DateTime> _entryGate
            = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private static readonly object      _startLock = new object();
        private static volatile bool        _started   = false;
        private static HttpListener         _listener;
        private static Thread               _listenerThread;

        // ── Registration ──────────────────────────────────────────────────────

        /// <summary>Subscribes an instance under its instrument and starts the listener on first use.</summary>
        internal static void Register(WebhookBridge instance)
        {
            string key = instance.InstrumentRoot;
            _subscribers.AddOrUpdate(
                key,
                _ => new List<WebhookBridge> { instance },
                (_, list) => { lock (list) { if (!list.Contains(instance)) list.Add(instance); } return list; });

            EnsureStarted();
            instance.OnRegistered();
        }

        /// <summary>Unsubscribes an instance; stops the listener when the last one leaves so the port is released.</summary>
        internal static void Deregister(WebhookBridge instance)
        {
            string key = instance.InstrumentRoot;
            List<WebhookBridge> list;
            if (_subscribers.TryGetValue(key, out list))
                lock (list) { list.Remove(instance); }

            // Stop listener when all subscribers are gone so the next Register gets a clean bind
            bool anySubscribers = false;
            foreach (var kvp in _subscribers)
                lock (kvp.Value) { if (kvp.Value.Count > 0) { anySubscribers = true; break; } }
            if (!anySubscribers)
                StopListener();
        }

        /// <summary>Closes the listener and releases the port so the next registration can bind cleanly.</summary>
        private static void StopListener()
        {
            _started = false;
            try { if (_listener != null) _listener.Close(); } catch { }
            _listener = null;
            NinjaTrader.Code.Output.Process("[BridgeRouter] Listener stopped — all subscribers deregistered.", PrintTo.OutputTab1);
        }

        // ── Entry gate ────────────────────────────────────────────────────────

        /// <summary>Claims the entry slot for one instrument on one account. Returns true only for the
        /// first caller; a second instance acting on the same signal gets false and must stand down.
        /// Claims older than 60 seconds are treated as abandoned and cleared first.</summary>
        internal static bool TryClaimEntry(string instrRoot, string accountName)
        {
            string key = instrRoot + "|" + accountName;

            // Expire stale claims (e.g. from a crash that skipped ReleaseEntry)
            PurgeStaleEntries();

            return _entryGate.TryAdd(key, DateTime.UtcNow);
        }

        /// <summary>Gives the entry slot back. Called when a signal is rejected or its trade has ended.</summary>
        internal static void ReleaseEntry(string instrRoot, string accountName)
        {
            string key = instrRoot + "|" + accountName;
            DateTime _;
            _entryGate.TryRemove(key, out _);
        }

        /// <summary>Drops claims older than 60 seconds, so a crash that skipped the release cannot block
        /// an instrument indefinitely.</summary>
        private static void PurgeStaleEntries()
        {
            var cutoff = DateTime.UtcNow.AddSeconds(-60);
            foreach (var kv in _entryGate)
                if (kv.Value < cutoff)
                {
                    DateTime _;
                    _entryGate.TryRemove(kv.Key, out _);
                }
        }

        // ── Listener ──────────────────────────────────────────────────────────

        /// <summary>Starts the listener once, using double-checked locking, on a background thread.</summary>
        private static void EnsureStarted()
        {
            if (_started) return;
            lock (_startLock)
            {
                if (_started) return;
                _listener = new HttpListener();
                _listener.Prefixes.Add("http://localhost:" + Port + "/");
                try
                {
                    _listener.Start();
                    _started = true;
                }
                catch (Exception ex)
                {
                    NinjaTrader.Code.Output.Process(
                        "[BridgeRouter] Failed to start HttpListener on port " + Port + ": " + ex.Message,
                        PrintTo.OutputTab1);
                    return;
                }

                _listenerThread = new Thread(ListenLoop) { IsBackground = true, Name = "BridgeRouter" };
                _listenerThread.Start();
                NinjaTrader.Code.Output.Process("[BridgeRouter] Listening on port " + Port, PrintTo.OutputTab1);
            }
        }

        /// <summary>Accept loop. Hands each request to the thread pool so a slow handler cannot block the next alert.</summary>
        private static void ListenLoop()
        {
            while (_started && _listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = _listener.GetContext(); }
                catch { break; }

                ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
            }
        }

        /// <summary>Reads the body, picks the target instances (all of them for commands, by instrument otherwise) and delivers it.</summary>
        private static void HandleRequest(HttpListenerContext ctx)
        {
            string body;
            try
            {
                using (var reader = new StreamReader(ctx.Request.InputStream,
                    ctx.Request.ContentEncoding))
                    body = reader.ReadToEnd();
            }
            catch
            {
                SendResponse(ctx, 400, "Bad request");
                return;
            }

            // Extract instrument root for routing ("MNQ", "MES", etc.)
            // Cmd payloads (arm/disarm/mode) broadcast to all.
            string instrRoot = ExtractInstrumentRoot(body);
            bool   isCmd     = IsCmdPayload(body);

            List<WebhookBridge> targets = new List<WebhookBridge>();
            if (isCmd)
            {
                foreach (var list in _subscribers.Values)
                    lock (list) { targets.AddRange(list); }
            }
            else if (!string.IsNullOrEmpty(instrRoot))
            {
                List<WebhookBridge> list;
                if (_subscribers.TryGetValue(instrRoot, out list))
                    lock (list) { targets.AddRange(list); }
            }

            // Snapshot to avoid mutation during fan-out
            var snapshot = targets.ToArray();
            foreach (var bridge in snapshot)
            {
                try { bridge.HandleSignal(body); }
                catch (Exception ex)
                {
                    NinjaTrader.Code.Output.Process(
                        "[BridgeRouter] HandleSignal error on " + bridge.InstrumentRoot + ": " + ex.Message,
                        PrintTo.OutputTab1);
                }
            }

            SendResponse(ctx, snapshot.Length > 0 ? 200 : 204,
                snapshot.Length > 0 ? "OK" : "No subscriber");
        }

        /// <summary>Writes the HTTP response. A 204 carries no body, as HTTP requires. Errors are
        /// ignored: the sender may already have disconnected.</summary>
        private static void SendResponse(HttpListenerContext ctx, int code, string body)
        {
            try
            {
                ctx.Response.StatusCode = code;
                if (code != 204)
                {
                    byte[] buf = System.Text.Encoding.UTF8.GetBytes(body);
                    ctx.Response.ContentLength64 = buf.Length;
                    ctx.Response.OutputStream.Write(buf, 0, buf.Length);
                }
                ctx.Response.OutputStream.Close();
            }
            catch { }
        }

        /// <summary>Reads the routing key from the raw body: the "symbol" or "ticker" field reduced to its
        /// instrument root. Done on the raw text so routing never depends on a full parse.</summary>
        private static string ExtractInstrumentRoot(string json)
        {
            var m = Regex.Match(
                json, "\"(?:symbol|ticker)\"\\s*:\\s*\"([^\"]+)\"");
            if (!m.Success) return null;
            string tv = m.Groups[1].Value.TrimEnd('!');
            tv = Regex.Replace(tv, @"\d+$", "");
            return tv;
        }

        /// <summary>True for command payloads (arm, disarm, mode), which are broadcast to every instance.</summary>
        private static bool IsCmdPayload(string json)
        {
            return Regex.IsMatch(
                json, "\"type\"\\s*:\\s*\"cmd\"");
        }
    }
}
