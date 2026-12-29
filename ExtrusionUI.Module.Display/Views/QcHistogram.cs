using System;
using System.Windows;
using System.Windows.Media;
using ExtrusionUI.Infrastructure.Capture;

namespace ExtrusionUI.Module.Display.Views
{
    /// <summary>
    /// Small D histogram of the current spool (<see cref="SpoolQcSnapshot.HistogramBins"/>), drawn in OnRender:
    /// neutral bars (one geometry), red ticks at lower/upper, orange ticks at the OOS limits, red edge marks when
    /// pairs fell outside the range. UI thread only; <see cref="SetSnapshot"/> at the QC rate (~4 Hz).
    /// </summary>
    internal sealed class QcHistogram : FrameworkElement
    {
        private static readonly Brush Back = Frozen(Color.FromRgb(0xF0, 0xF0, 0xF0));
        private static readonly Brush Bar = Frozen(Color.FromRgb(0x78, 0x90, 0x9C));
        private static readonly Brush EdgeBrush = Frozen(Color.FromRgb(0xC6, 0x28, 0x28));
        private static readonly Pen LimitPen = FrozenPen(Color.FromRgb(0xE5, 0x39, 0x35), 1.5);
        private static readonly Pen OosPen = FrozenPen(Color.FromRgb(0xFB, 0x8C, 0x00), 1.5);
        private static readonly Pen BasePen = FrozenPen(Color.FromRgb(0xBD, 0xBD, 0xBD), 1);

        private int[] _bins;
        private double _lo = double.NaN, _hi = double.NaN, _upper, _lower, _outUpper, _outLower;
        private long _under, _over;

        public void SetSnapshot(SpoolQcSnapshot s)
        {
            if (ReferenceEquals(s.HistogramBins, _bins) && s.HistogramLow == _lo && s.HistogramUnder == _under && s.HistogramOver == _over
                && s.Upper == _upper && s.Lower == _lower && s.OutUpper == _outUpper && s.OutLower == _outLower) return;
            _bins = s.HistogramBins; _lo = s.HistogramLow; _hi = s.HistogramHigh;
            _under = s.HistogramUnder; _over = s.HistogramOver;
            _upper = s.Upper; _lower = s.Lower; _outUpper = s.OutUpper; _outLower = s.OutLower;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 4 || h < 4) return;
            dc.DrawRectangle(Back, null, new Rect(0, 0, w, h));
            int[] bins = _bins;
            if (bins == null || double.IsNaN(_lo) || !(_hi > _lo)) return;

            int max = 0;
            for (int i = 0; i < bins.Length; i++) if (bins[i] > max) max = bins[i];
            if (max > 0)
            {
                double bw = w / bins.Length, top = 2, avail = h - top;
                var g = new StreamGeometry();
                using (StreamGeometryContext ctx = g.Open())
                {
                    for (int i = 0; i < bins.Length; i++)
                    {
                        if (bins[i] == 0) continue;
                        double bh = Math.Max(1, avail * bins[i] / max);
                        double x0 = i * bw, x1 = x0 + Math.Max(1, bw - 0.6);
                        ctx.BeginFigure(new Point(x0, h), true, true);
                        ctx.LineTo(new Point(x0, h - bh), false, false);
                        ctx.LineTo(new Point(x1, h - bh), false, false);
                        ctx.LineTo(new Point(x1, h), false, false);
                    }
                }
                g.Freeze();
                dc.DrawGeometry(Bar, null, g);
            }
            dc.DrawLine(BasePen, new Point(0, h - 0.5), new Point(w, h - 0.5));

            double scale = w / (_hi - _lo);
            void Tick(double v, Pen p)
            {
                if (double.IsNaN(v) || v < _lo || v > _hi) return;
                double x = Math.Round((v - _lo) * scale) + 0.5;
                dc.DrawLine(p, new Point(x, 0), new Point(x, h));
            }
            if (_outUpper != _upper) Tick(_outUpper, OosPen);
            if (_outLower != _lower) Tick(_outLower, OosPen);
            Tick(_upper, LimitPen);
            Tick(_lower, LimitPen);

            // Pairs outside the plotted range: red wedge at that edge.
            if (_under > 0) dc.DrawRectangle(EdgeBrush, null, new Rect(0, 0, 3, h));
            if (_over > 0) dc.DrawRectangle(EdgeBrush, null, new Rect(w - 3, 0, 3, h));
        }

        private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        private static Pen FrozenPen(Color c, double t) { var p = new Pen(Frozen(c), t); p.Freeze(); return p; }
    }
}
