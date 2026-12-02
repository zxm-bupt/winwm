using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WinWM.Core;

namespace WinWM.App;

/// <summary>
/// Renders the desktop pills into a premultiplied BGRA bitmap (the format UpdateLayeredWindow
/// expects). Used by the embedded indicator, which has no WPF window of its own.
/// </summary>
internal static class IndicatorRenderer
{
    private const double PillHeight = 22, PillMinWidth = 24, PillPadding = 6, PillGap = 2, Corner = 4, FontSize = 12;

    public sealed record Result(byte[] Pixels, int Width, int Height, int[] Starts, int[] Ends)
    {
        /// <summary>Desktop index under client x (physical pixels), or -1.</summary>
        public int HitTest(int x)
        {
            for (int i = 0; i < Starts.Length; i++)
                if (x >= Starts[i] && x < Ends[i])
                    return i;
            return -1;
        }

        public int FirstPillCenterX => Starts.Length > 0 ? (Starts[0] + Ends[0]) / 2 : Width / 2;
    }

    public static Result Render(DesktopSnapshot s, bool lightTaskbar, Color accent, double scale)
    {
        var family = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var normal = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var semibold = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        Brush text = Frozen(lightTaskbar ? Color.FromArgb(0xE4, 0, 0, 0) : Colors.White);
        Brush idle = Frozen(lightTaskbar ? Color.FromArgb(0x14, 0, 0, 0) : Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        Brush current = Frozen(accent);

        int n = s.WindowCounts.Count;
        var starts = new int[n];
        var ends = new int[n];
        var visual = new DrawingVisual();
        double x = 0;
        using (DrawingContext dc = visual.RenderOpen())
        {
            if (s.Paused)
                dc.PushOpacity(0.45);
            for (int i = 0; i < n; i++)
            {
                bool isCurrent = i == s.Current;
                x += PillGap;
                var label = new FormattedText(s.WindowCounts[i].ToString(CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, isCurrent ? semibold : normal,
                    FontSize, isCurrent ? Brushes.White : text, scale);
                double w = Math.Max(PillMinWidth, label.Width + 2 * PillPadding);
                dc.DrawRoundedRectangle(isCurrent ? current : idle, null, new System.Windows.Rect(x, 0, w, PillHeight), Corner, Corner);
                dc.DrawText(label, new Point(x + (w - label.Width) / 2, (PillHeight - label.Height) / 2));
                starts[i] = (int)Math.Floor(x * scale);
                ends[i] = (int)Math.Ceiling((x + w) * scale);
                x += w + PillGap;
            }
            if (s.Paused)
                dc.Pop();
        }

        int pw = Math.Max(1, (int)Math.Ceiling(x * scale));
        int ph = Math.Max(1, (int)Math.Ceiling(PillHeight * scale));
        var bitmap = new RenderTargetBitmap(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[pw * ph * 4];
        bitmap.CopyPixels(pixels, pw * 4, 0);
        return new Result(pixels, pw, ph, starts, ends);
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
