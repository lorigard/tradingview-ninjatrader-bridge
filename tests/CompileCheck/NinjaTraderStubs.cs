//
// NinjaTraderStubs.cs — the slice of the NinjaTrader 8 API that the bridge uses, as empty shells.
//
// Purpose
//   Lets the bridge sources be compiled (and therefore type-checked) outside NinjaTrader.
//   See CompileCheck.csproj. Nothing here executes: every member is a no-op or returns a
//   default value.
//
// Accuracy
//   Signatures were written from how the bridge calls the API, not copied from NinjaTrader's
//   assemblies. A clean compile here means the bridge is internally consistent; it does not
//   prove a signature matches the real platform. The final check is always a compile inside
//   NinjaTrader itself.
//

using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Threading;
using NinjaTrader.Cbi;
using NinjaTrader.Gui.Tools;

namespace NinjaTrader.Core
{
    public static class Globals
    {
        public static string UserDataDir { get { return string.Empty; } }
    }
}

namespace NinjaTrader.Code
{
    public static class Output
    {
        public static void Process(string message, NinjaTrader.NinjaScript.PrintTo printTo) { }
    }
}

namespace NinjaTrader.Cbi
{
    public enum OrderState { Unknown, Accepted, Working, Filled, Cancelled, Rejected }
    public enum OrderAction { Buy, Sell, SellShort, BuyToCover }
    public enum OrderType { Market, Limit, StopMarket }
    public enum MarketPosition { Flat, Long, Short }
    public enum ErrorCode { NoError }
    public enum Currency { UsDollar }

    public enum AccountItem
    {
        NetLiquidation, RealizedProfitLoss, UnrealizedProfitLoss,
        ExcessIntradayMargin, CashValue, TrailingMaxDrawdown
    }

    public class MasterInstrument
    {
        public string Name { get; set; }
        public double RoundToTickSize(double price) { return price; }
    }

    public class Instrument
    {
        public string FullName { get; set; }
        public MasterInstrument MasterInstrument { get; set; }
    }

    public class Order
    {
        public string Name { get; set; }
        public string Oco { get; set; }
        public OrderState OrderState { get; set; }
        public Instrument Instrument { get; set; }
    }

    public class Execution
    {
        public string Name { get; set; }
    }

    public class Position
    {
        public Instrument Instrument { get; set; }
        public MarketPosition MarketPosition { get; set; }
        public int Quantity { get; set; }
    }

    public class Account
    {
        public static List<Account> All { get { return new List<Account>(); } }
        public string Name { get; set; }
        public List<Order> Orders { get { return new List<Order>(); } }
        public List<Position> Positions { get { return new List<Position>(); } }
        public double Get(AccountItem item, Currency currency) { return 0; }
    }
}

namespace NinjaTrader.Data
{
    public interface ISeries<T>
    {
        T this[int barsAgo] { get; }
    }
}

namespace NinjaTrader.Gui.Tools
{
    public class SimpleFont
    {
        public SimpleFont(string family, int size) { }
    }
}

namespace NinjaTrader.NinjaScript
{
    public enum State { SetDefaults, Configure, Active, DataLoaded, Historical, Transition, Realtime, Terminated }
    public enum Calculate { OnBarClose, OnEachTick, OnPriceChange }
    public enum StartBehavior { WaitUntilFlat, ImmediatelySubmit }
    public enum PrintTo { OutputTab1, OutputTab2 }

    [AttributeUsage(AttributeTargets.Property)]
    public sealed class NinjaScriptPropertyAttribute : Attribute { }

    public abstract class NinjaScriptBase
    {
        public State State { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public Calculate Calculate { get; set; }
        public bool IsOverlay { get; set; }
        public Instrument Instrument { get; set; }
        public double TickSize { get { return 0; } }
        public Dispatcher Dispatcher { get { return null; } }
        public NinjaTrader.Data.ISeries<double> High { get { return null; } }
        public NinjaTrader.Data.ISeries<double> Low { get { return null; } }

        public void Print(object message) { }
        public void RemoveDrawObject(string tag) { }
        public double GetCurrentBid(int barsInProgressIndex) { return 0; }
        public double GetCurrentAsk(int barsInProgressIndex) { return 0; }

        protected virtual void OnStateChange() { }
        protected virtual void OnBarUpdate() { }
    }
}

namespace NinjaTrader.NinjaScript.Indicators
{
    public class ATR : NinjaTrader.Data.ISeries<double>
    {
        public double this[int barsAgo] { get { return 0; } }
    }
}

namespace NinjaTrader.NinjaScript.DrawingTools
{
    public enum TextPosition { TopLeft, TopRight, BottomLeft, BottomRight, Center }

    public static class Draw
    {
        public static object HorizontalLine(NinjaScriptBase owner, string tag, double y, Brush brush) { return null; }
        public static object ArrowUp(NinjaScriptBase owner, string tag, bool isAutoScale, int barsAgo, double y, Brush brush) { return null; }
        public static object ArrowDown(NinjaScriptBase owner, string tag, bool isAutoScale, int barsAgo, double y, Brush brush) { return null; }
        public static object TextFixed(NinjaScriptBase owner, string tag, string text, TextPosition textPosition,
            Brush textBrush, SimpleFont font, Brush outlineBrush, Brush areaBrush, int areaOpacity) { return null; }
    }
}

namespace NinjaTrader.NinjaScript.Strategies
{
    public abstract class Strategy : NinjaScriptBase
    {
        public bool IsUnmanaged { get; set; }
        public StartBehavior StartBehavior { get; set; }
        public Account Account { get; set; }

        public NinjaTrader.NinjaScript.Indicators.ATR ATR(int period) { return null; }

        public Order SubmitOrderUnmanaged(int selectedBarsInProgress, OrderAction orderAction, OrderType orderType,
            int quantity, double limitPrice, double stopPrice, string oco, string signalName) { return null; }
        public void CancelOrder(Order order) { }

        protected virtual void OnOrderUpdate(Order order, double limitPrice, double stopPrice, int quantity, int filled,
            double averageFillPrice, OrderState orderState, DateTime time, ErrorCode error, string comment) { }
        protected virtual void OnExecutionUpdate(Execution execution, string executionId, double price, int quantity,
            MarketPosition marketPosition, string orderId, DateTime time) { }
        protected virtual void OnPositionUpdate(Position position, double averagePrice, int quantity,
            MarketPosition marketPosition) { }
    }
}
