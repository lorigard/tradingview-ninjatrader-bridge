//
// BridgeConfirmDialog.cs — the Semi-mode confirmation window.
//
// Shows the resolved trade (account, direction, prices, quantity, dollar risk and reward) and
// waits for the operator. Built in code as a topmost WPF window so it appears above the
// charting application that raised the alert. When the risk guard has objected, the reason is
// shown and the submit buttons are disabled: the operator sees why, but cannot override.
//

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace NinjaTrader.NinjaScript.AddOns
{
    /// <summary>Which button closed the confirmation dialog. SingleTp and ScaleOut currently lead to
    /// the same order; see WebhookBridge.ShowConfirmDialog.</summary>
    public enum ConfirmDialogResult { Cancelled, SingleTp, ScaleOut }

    /// <summary>Modal confirmation dialog for Semi mode. Must be shown from the UI thread.</summary>
    public static class BridgeConfirmDialog
    {
        /// <summary>Shows the trade and blocks until the operator chooses.</summary>
        /// <param name="s">The resolved trade to display.</param>
        /// <param name="warningReason">When not null, the risk guard's objection: it is displayed
        /// and the submit buttons are disabled.</param>
        /// <returns>The button the operator chose; Cancelled if the window was closed.</returns>
        public static ConfirmDialogResult Show(BridgeTradeSignal s, string warningReason = null)
        {
            ConfirmDialogResult result = ConfirmDialogResult.Cancelled;
            bool isBlocked = warningReason != null;

            string src = s.Source ?? "";

            var win = new Window
            {
                Title           = string.Format("LG Bridge [{0}]  —  {1}  {2}", src, s.Side, s.NtInstrument),
                Width           = 500,
                Height          = isBlocked ? 370 : 330,   // extra 40 px for the warning row
                Topmost         = true,
                ResizeMode      = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background      = new SolidColorBrush(Color.FromRgb(30, 30, 30))
            };

            // Banner colour: green for BUY, red for SELL
            bool isBuy = s.Side == "BUY";
            var bannerBrush = isBuy
                ? new SolidColorBrush(Color.FromRgb(0, 140, 0))
                : new SolidColorBrush(Color.FromRgb(180, 0, 0));

            double slPerContract = s.Qty > 0 ? s.DollarRisk   / s.Qty : 0;
            double tpPerContract = s.Qty > 0 ? s.DollarReward / s.Qty : 0;

            string details = string.Format(
                "Account:      {0}\n"  +
                "Direction:    {1}\n"  +
                "Entry:        {2:N4}\n"  +
                "Stop Loss:    {3:N4}  ({4} ticks   ${5:N0}/contract)\n" +
                "Take Profit:  {6:N4}  ({7} ticks   ${8:N0}/contract)\n" +
                "Contracts:    {9}\n"  +
                "R:R:          1:{10:F2}\n" +
                "$ Risk:       ${11:N0}   →   Reward ${12:N0}",
                s.AccountName,
                s.Side,
                s.Entry,
                s.Sl, s.SlTicks, slPerContract,
                s.Tp, s.TpTicks, tpPerContract,
                s.Qty,
                s.Rr,
                s.DollarRisk, s.DollarReward);

            var stack = new StackPanel { Margin = new Thickness(0) };

            // Coloured banner
            var banner = new TextBlock
            {
                Text       = string.Format("  [{0}]  {1}  {2}", src, s.Side, s.NtInstrument),
                FontSize   = 16,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                Background = bannerBrush,
                Padding    = new Thickness(10, 6, 10, 6)
            };

            // Detail text
            var body = new TextBlock
            {
                Text       = details,
                FontFamily = new FontFamily("Consolas"),
                FontSize   = 12,
                Foreground = Brushes.LightGray,
                Margin     = new Thickness(12, 10, 12, 10)
            };

            // Buttons
            var btnRow = new StackPanel
            {
                Orientation         = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin              = new Thickness(0, 4, 0, 10)
            };

            var btn1Tp = new Button
            {
                Content    = "Submit — 1 TP",
                Width      = 130,
                Height     = 32,
                Margin     = new Thickness(0, 0, 8, 0),
                FontWeight = FontWeights.Bold,
                Background = isBlocked ? new SolidColorBrush(Color.FromRgb(60, 60, 60)) : bannerBrush,
                Foreground = isBlocked ? new SolidColorBrush(Color.FromRgb(100, 100, 100)) : Brushes.White,
                IsEnabled  = !isBlocked
            };
            btn1Tp.Click += (sender, e) => { result = ConfirmDialogResult.SingleTp; win.Close(); };

            var btnScale = new Button
            {
                Content    = "Submit — Scale Out",
                Width      = 150,
                Height     = 32,
                Margin     = new Thickness(0, 0, 8, 0),
                FontWeight = FontWeights.Bold,
                Background = isBlocked ? new SolidColorBrush(Color.FromRgb(60, 60, 60)) : bannerBrush,
                Foreground = isBlocked ? new SolidColorBrush(Color.FromRgb(100, 100, 100)) : Brushes.White,
                IsEnabled  = !isBlocked
            };
            btnScale.Click += (sender, e) => { result = ConfirmDialogResult.ScaleOut; win.Close(); };

            var btnCancel = new Button
            {
                Content    = "Cancel",
                Width      = 80,
                Height     = 32,
                Background = new SolidColorBrush(Color.FromRgb(60, 60, 60)),
                Foreground = Brushes.LightGray
            };
            btnCancel.Click += (sender, e) => { result = ConfirmDialogResult.Cancelled; win.Close(); };

            btnRow.Children.Add(btn1Tp);
            btnRow.Children.Add(btnScale);
            btnRow.Children.Add(btnCancel);

            stack.Children.Add(banner);
            stack.Children.Add(body);

            // Warning row — shown only when a risk guard has blocked the order
            if (isBlocked)
            {
                var warnText = new TextBlock
                {
                    Text            = "\u26A0 BLOCKED: " + warningReason,
                    FontFamily      = new FontFamily("Consolas"),
                    FontSize        = 11,
                    Foreground      = new SolidColorBrush(Color.FromRgb(255, 200, 0)),
                    Background      = new SolidColorBrush(Color.FromRgb(60, 40, 0)),
                    Margin          = new Thickness(12, 0, 12, 6),
                    Padding         = new Thickness(8, 4, 8, 4),
                    TextWrapping    = TextWrapping.Wrap
                };
                stack.Children.Add(warnText);
            }

            stack.Children.Add(btnRow);

            win.Content = stack;
            win.ShowDialog();   // blocks until closed

            return result;
        }
    }
}
