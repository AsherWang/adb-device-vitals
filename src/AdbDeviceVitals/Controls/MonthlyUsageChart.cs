using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using AdbDeviceVitals.Services;

namespace AdbDeviceVitals.Controls
{
    public sealed class MonthlyUsageChart : FrameworkElement
    {
        private static readonly Pen Actual = CreateActualPen();
        private static readonly Brush DailyBar = CreateDailyBarBrush();
        private static readonly Typeface Font = new("Segoe UI");
        private UsageStats _stats;
        private Brush _cachedForeground;
        private Pen _gridPen;
        private Pen _referencePen;

        private void EnsureForegroundPens(Brush foreground)
        {
            if (ReferenceEquals(foreground, _cachedForeground) && _gridPen != null && _referencePen != null) return;
            _cachedForeground = foreground;
            var grid = new Pen(foreground, 1);
            if (grid.CanFreeze) grid.Freeze();
            _gridPen = grid;
            var reference = new Pen(foreground, 1.4) { DashStyle = DashStyles.Dash };
            if (reference.CanFreeze) reference.Freeze();
            _referencePen = reference;
        }

        private static Pen CreateActualPen()
        {
            var brush = new SolidColorBrush(Color.FromRgb(32, 139, 202));
            brush.Freeze();
            var pen = new Pen(brush, 2);
            pen.Freeze();
            return pen;
        }

        private static Brush CreateDailyBarBrush()
        {
            var brush = new SolidColorBrush(Color.FromArgb(155, 216, 153, 64));
            brush.Freeze();
            return brush;
        }

        internal void SetStats(UsageStats stats)
        {
            _stats = stats;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            base.OnRender(drawing);
            if (ActualWidth < 110 || ActualHeight < 50) return;
            var foreground = TextElement.GetForeground(this);
            FormattedText Label(string text) => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                Font, 11, foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip);

            if (_stats == null || _stats.SampleCount == 0)
            {
                drawing.DrawText(Label("暂无本月采样"), new Point(0, 8));
                return;
            }

            DateTime start = _stats.MonthStart;
            DateTime end = start.AddMonths(1);
            double max = _stats.AllowanceG ?? 0;
            foreach (var sample in _stats.MonthPoints) max = Math.Max(max, sample.RemainingG);
            double peakDay = _stats.DailyG.Max();
            // 右轴独立缩放，步长保留一位有效数字，使中线和顶线都有易读的刻度。
            double step = Math.Max(0.01, Math.Pow(10, Math.Floor(Math.Log10(Math.Max(0.01, peakDay / 2)))));
            double dailyMax = 2 * step * Math.Ceiling(peakDay / (2 * step));
            FormattedText Tick(double value) => Label(value.ToString("0.##"));
            double AxisWidth(double limit) => Math.Max(Tick(limit).Width, Tick(limit / 2).Width) + 8;
            double left = AxisWidth(max);
            var plot = new Rect(left, 10, Math.Max(1, ActualWidth - left - AxisWidth(dailyMax)), ActualHeight - 34);
            double X(DateTime date) => plot.Left + plot.Width * ((date - start) / (end - start));
            double Y(double g) => max > 0 ? plot.Bottom - plot.Height * (g / max) : plot.Bottom;
            EnsureForegroundPens(foreground);
            for (int i = 0; i <= 2; i++)
            {
                double g = max * i / 2;
                double y = plot.Bottom - plot.Height * i / 2;
                drawing.PushOpacity(0.16);
                drawing.DrawLine(_gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
                drawing.Pop();
                if (max > 0 || i == 0)
                {
                    var tick = Tick(g);
                    drawing.DrawText(tick, new Point(plot.Left - tick.Width - 6, y - tick.Height / 2));
                }
                if (dailyMax > 0 || i == 0)
                {
                    var tick = Tick(dailyMax * i / 2);
                    drawing.DrawText(tick, new Point(plot.Right + 6, y - tick.Height / 2));
                }
            }
            int days = DateTime.DaysInMonth(start.Year, start.Month);
            double dayWidth = plot.Width / days;
            for (int day = 1; day <= days; day++)
            {
                double usage = _stats.DailyG[day];
                if (usage <= 0) continue;
                double height = plot.Height * (usage / dailyMax);
                double x = plot.Left + (day - 1 + 0.15) * dayWidth;
                drawing.DrawRectangle(DailyBar, null, new Rect(x, plot.Bottom - height, dayWidth * 0.7, height));
            }
            var middle = start.AddDays(14);
            var middleLabel = Label("15日");
            var lastLabel = Label("月底");
            drawing.DrawText(Label(start.ToString("M月1日")), new Point(plot.Left, plot.Bottom + 4));
            drawing.DrawText(middleLabel, new Point(X(middle) - middleLabel.Width / 2, plot.Bottom + 4));
            drawing.DrawText(lastLabel, new Point(plot.Right - lastLabel.Width, plot.Bottom + 4));

            if (_stats.AllowanceG is double budget)
            {
                drawing.PushOpacity(0.65);
                drawing.DrawLine(_referencePen, new Point(plot.Left, Y(budget)), plot.BottomRight);
                drawing.Pop();
            }
            Point? previous = null;
            foreach (var sample in _stats.MonthPoints)
            {
                var point = new Point(X(sample.Timestamp), Y(sample.RemainingG));
                if (previous.HasValue) drawing.DrawLine(Actual, previous.Value, point);
                previous = point;
            }
            foreach (var sample in _stats.MonthPoints)
            {
                var point = new Point(X(sample.Timestamp), Y(sample.RemainingG));
                drawing.DrawEllipse(sample.Measured ? Actual.Brush : null, Actual, point, 2.6, 2.6);
            }
        }
    }
}
