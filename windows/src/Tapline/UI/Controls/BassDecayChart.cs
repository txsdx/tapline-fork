using System.Windows;
using System.Windows.Media;
using Tapline.Core;
using Tapline.Infrastructure;

namespace Tapline.UI.Controls;

/// <summary>The waterfall shown as a heatmap, so adjacent time slices remain legible on narrow windows.</summary>
sealed class BassDecayChart(RoomDecay.Waterfall waterfall) : FrameworkElement
{
    private static readonly Brush[] Palette = Enumerable.Range(0, 46).Select(i =>
        new SolidColorBrush(Color.FromRgb((byte)(20 + 5 * i), (byte)(28 + 3 * i), (byte)(58 - i / 2))).Frozen()).ToArray();

    protected override void OnRender(DrawingContext dc)
    {
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawRoundedRectangle(Theme.Panel, new Pen(Theme.PanelStroke, 1), bounds, 8, 8);
        var plot = new Rect(52, 10, Math.Max(1, ActualWidth - 68), Math.Max(1, ActualHeight - 32));
        double width = plot.Width / waterfall.Frequencies.Length;
        double height = plot.Height / waterfall.Seconds.Length;
        for (int row = 0; row < waterfall.Seconds.Length; row++)
        {
            for (int column = 0; column < waterfall.Frequencies.Length; column++)
            {
                int color = (int)Math.Round(Math.Clamp(waterfall.LevelsDb[row][column], -45, 0)) + 45;
                dc.DrawRectangle(Palette[color], null, new Rect(plot.Left + column * width, plot.Top + row * height, width, height));
            }
            if (row % 2 == 0)
            {
                var time = Theme.Label(L.F("%.0f ms", waterfall.Seconds[row] * 1000), 9, Theme.GridLabel);
                dc.DrawText(time, new Point(plot.Left - time.Width - 5, plot.Top + (row + 0.5) * height - time.Height / 2));
            }
        }
        foreach (int frequency in new[] { 20, 50, 100, 200, 300 })
        {
            double x = plot.Left + Math.Log(frequency / 20.0) / Math.Log(15) * plot.Width;
            var label = Theme.Label(L.F("%d Hz", frequency), 9, Theme.GridLabel);
            dc.DrawText(label, new Point(Math.Clamp(x - label.Width / 2, 0, Math.Max(0, ActualWidth - label.Width)), plot.Bottom + 4));
        }
    }
}
