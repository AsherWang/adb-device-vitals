using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using AdbDeviceVitals.Services;

namespace AdbDeviceVitals.Controls
{
    /// <summary>
    /// 详情窗里单个运营商 tab 的内容：账户 / 套餐余量 / 用量统计。
    /// 广电、电信两个 tab 各放一个实例，填充逻辑共用。
    /// 数据填充入口用基础类型参数，便于渲染测试用反射注入样例。
    /// </summary>
    public partial class TrafficCarrierPanel : UserControl
    {
        private TrafficSessionHistory _history;

        internal void SetHistory(TrafficSessionHistory history)
        {
            if (_history != null) _history.Updated -= RefreshHistory;
            _history = history;
            if (history != null) history.Updated += RefreshHistory;
            RefreshHistory();
        }

        private void RefreshHistory()
        {
            SessionList.ItemsSource = _history?.Runs;
            SessionList.Items.Refresh();
            SessionEmpty.Visibility = SessionList.Items.Count == 0
                ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        }

        private void LoginMethodChanged(object sender, SelectionChangedEventArgs e)
        {
            var box = (ComboBox)sender;
            if (box.DataContext is TrafficSessionRun run && box.SelectedItem is ComboBoxItem item)
                _history?.SetLoginMethod(run, (string)item.Content);
        }

        public TrafficCarrierPanel()
        {
            InitializeComponent();
        }

        internal void SetQueryStatus(string carrier, bool loggedIn, bool expired, bool hasTraffic, bool pendingFailure)
        {
            LoginButton.Visibility = loggedIn ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
            if (!loggedIn)
                SummaryText.Text = expired ? carrier + "登录可能已过期，当前无法获取套餐余量。"
                    : "尚未确认" + carrier + "登录状态，当前无法获取套餐余量。";
            else if (pendingFailure && hasTraffic)
                SummaryText.Text = "本次暂时无法获取余量，以下为上次成功读取的数据。";
            else
                SummaryText.Text = hasTraffic ? string.Empty : "暂未读到套餐余量，可点击刷新重试。";
            QueryNotice.Visibility = SummaryText.Text.Length == 0
                ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        }

        internal void Apply(BroadnetTraffic traffic, UsageStats stats)
        {
            BalanceText.Text = string.IsNullOrEmpty(traffic?.Balance) ? "—" : traffic.Balance + " 元";
            SpendText.Text = string.IsNullOrEmpty(traffic?.MonthlySpend) ? "—" : traffic.MonthlySpend + " 元";
            UsedText.Text = traffic != null && traffic.Packages.Count > 0 && double.IsFinite(traffic.MonthlyUsedKb)
                && traffic.MonthlyUsedKb >= 0 ? FormatG(BroadnetUsageStore.ToG(traffic.MonthlyUsedKb)) : "—";
            RemainingText.Text = traffic?.RemainingG is double remaining ? FormatG(remaining) : "—";
            UpdatePackages(traffic);
            ApplyUsageCore(stats);
        }

        private void UpdatePackages(BroadnetTraffic traffic)
        {
            List<PackageRow> rows = new List<PackageRow>();
            if (traffic?.Packages != null)
            {
                foreach (BroadnetPackage pkg in traffic.Packages)
                {
                    if (pkg == null || string.IsNullOrWhiteSpace(pkg.Name)) continue;
                    string unit = string.IsNullOrWhiteSpace(pkg.Unit) ? "G" : pkg.Unit.Trim();
                    string remainText = string.IsNullOrWhiteSpace(pkg.Remain)
                        ? (double.IsFinite(pkg.RemainKb) && pkg.RemainKb >= 0 ? FormatG(BroadnetUsageStore.ToG(pkg.RemainKb)) : "—")
                        : pkg.Remain.Trim() + " " + unit;
                    string usedText = string.IsNullOrWhiteSpace(pkg.Used)
                        ? (double.IsFinite(pkg.UsedKb) && pkg.UsedKb >= 0 ? FormatG(BroadnetUsageStore.ToG(pkg.UsedKb)) : "—")
                        : pkg.Used.Trim() + " " + unit;
                    string detail = "剩余 " + remainText + " · 已用 " + usedText;
                    if (!string.IsNullOrWhiteSpace(pkg.Total))
                        detail += " / 共 " + pkg.Total.Trim() + " " + unit;
                    rows.Add(new PackageRow { Name = pkg.Name.Trim(), Detail = detail });
                }
            }
            PackagesList.ItemsSource = rows;
            PackagesCard.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private sealed class PackageRow
        {
            public string Name { get; set; }
            public string Detail { get; set; }
        }

        internal void ApplyUsageCore(UsageStats stats)
        {
            MonthlyChart.SetStats(stats);
            if (stats == null || stats.SampleCount == 0)
            {
                UsageTodayText.Text = "—";
                UsageMonthText.Text = "—";
                UsageAvgText.Text = "—";
                return;
            }
            ApplyUsageNumbers(stats.TodayUsedG, stats.MonthRecordedG, stats.DailyAverageG);
        }

        internal void ApplyUsageNumbers(double today, double month, double avg)
        {
            UsageTodayText.Text = FormatG(today);
            UsageMonthText.Text = FormatG(month);
            UsageAvgText.Text = FormatG(avg) + "/天";
        }

        private static string FormatG(double g)
        {
            return g.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " G";
        }
    }
}
