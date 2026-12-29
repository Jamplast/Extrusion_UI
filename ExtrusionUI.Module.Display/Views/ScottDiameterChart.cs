using System;
using System.Windows;
using System.Windows.Forms.Integration;
using ExtrusionUI.Infrastructure.Capture;
using ScottPlot;
using ScottPlot.Interactivity;
using ScottPlot.Interactivity.UserActionResponses;
using ScottPlot.Plottables;
using ScottPlot.TickGenerators;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace ExtrusionUI.Module.Display.Views
{
    /// <summary>
    /// ScottPlot 5 diameter chart fed from a <see cref="CaptureStore"/>. UI thread only; no allocation per point.
    ///
    /// X is plotted in seconds relative to a fixed origin, never in OADate:
    ///  - realtime: X limits stay 0..5 s and the data is shifted, so ScottPlot sees no axis-limit change and renders
    ///    once per Refresh (a scrolling axis makes it render twice). Time labels are rebuilt every frame.
    ///  - historical: origin = capture start; left-drag draws a zoom rectangle (X only, Y is re-pinned),
    ///    double-click or <see cref="ZoomOutAll"/> returns to following the whole capture.
    /// Data comes pre-decimated per pixel column (min/max pairs), so each curve is ~2 points per pixel.
    ///
    /// Optional ovality trace (right axis, toggled from the legend, shared by all charts): derived per 2-pixel column
    /// from the same decimated X/Y points as |avg X points - avg Y points| (the column's min/max midrange, or the
    /// raw samples when the window holds few). An approximation of |X-Y|: it follows ovality drift (an oval die),
    /// not per-sample noise; the exact per-pair values are in the spool QC statistics. No per-sample storage.
    /// </summary>
    internal sealed class ScottDiameterChart
    {
        public const double RealtimeWindowSec = 5.0;
        private const int MaxPixels = 4096;
        private const double SecPerDay = 86400.0;

        /// <summary>Raised by the view model's "reset graph" button; historical charts zoom out.</summary>
        public static event Action ZoomOutAllRequested;
        public static void RequestZoomOutAll() => ZoomOutAllRequested?.Invoke();

        public FrameworkElement Element { get; }
        public bool IsZoomed => _zoomed;

        private readonly IPlotControl _ctl;
        private readonly Plot _plot;
        private readonly bool _historical;
        // 2 points per pixel column plus room for one NaN gap break between any two of them (GapBreaks).
        private readonly double[][] _xs = { new double[4 * MaxPixels + 8], new double[4 * MaxPixels + 8] };
        private readonly double[][] _ys = { new double[4 * MaxPixels + 8], new double[4 * MaxPixels + 8] };

        /// <summary>
        /// Data gaps longer than this (seconds; LaserSignal GapThreshold, set by the view) break the trace instead of being
        /// bridged by a straight line. The break threshold is never below 2.5 pixel columns (decimation spacing).
        /// </summary>
        public static double GapSeconds { get; set; } = 0.1;
        private readonly SignalXY[] _curves = new SignalXY[2];
        private readonly HorizontalLine _nominal, _upper, _lower;
        private double _yMin = 1.675, _yMax = 1.825;

        // Ovality trace: one point per pixel column, preallocated; bucket accumulators reused every frame.
        private static readonly Color OvColor = new Color(156, 39, 176);
        private readonly double[] _oxs = new double[2 * MaxPixels + 4], _oys = new double[2 * MaxPixels + 4];
        private readonly double[] _bSumX = new double[MaxPixels], _bSumY = new double[MaxPixels];
        private readonly int[] _bCntX = new int[MaxPixels], _bCntY = new int[MaxPixels];
        private readonly SignalXY _ovCurve;
        private readonly HorizontalLine _ovLimitLine;
        private double _ovLimit = double.NaN, _ovAxisMax = 0.05;
        private NumericManual _ovTicks;
        private System.Windows.Controls.Primitives.ToggleButton _ovToggle;
        private readonly int[] _lastN = new int[2];
        private double _lastLo, _lastHi = 1;
        private int _lastPx = 1;

        /// <summary>Ovality trace on/off for every chart (persisted by the view through <see cref="OvalityVisibleChanged"/>).</summary>
        public static bool OvalityVisible { get; private set; }
        public static event Action OvalityVisibleChanged;
        public static void SetOvalityVisible(bool visible)
        {
            if (visible == OvalityVisible) return;
            OvalityVisible = visible;
            OvalityVisibleChanged?.Invoke();
        }

        private CaptureStore _store;
        private bool _zoomed, _forceRedraw;
        private double _drawnLo = double.NaN, _drawnHi = double.NaN;
        private double _lastAutoOa;

        public ScottDiameterChart(string title, bool historical, bool formsHost)
        {
            _historical = historical;
            FrameworkElement plotElement;
            if (formsHost)
            {
                var fp = new ScottPlot.WinForms.FormsPlot();
                fp.MouseDoubleClick += (s, e) => ZoomOutAll();
                _ctl = fp; _plot = fp.Plot;
                plotElement = new WindowsFormsHost { Child = fp };
            }
            else
            {
                var wp = new ScottPlot.WPF.WpfPlot();
                wp.MouseDoubleClick += (s, e) => ZoomOutAll();
                _ctl = wp; _plot = wp.Plot;
                plotElement = wp;
            }
            _plotElement = plotElement;

            // Title + legend share one compact WPF row above the plot (static: never redrawn per frame).
            var grid = new System.Windows.Controls.Grid { Background = System.Windows.Media.Brushes.White };
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var header = BuildHeader(title);
            System.Windows.Controls.Grid.SetRow(header, 0);
            System.Windows.Controls.Grid.SetRow(plotElement, 1);
            grid.Children.Add(header);
            grid.Children.Add(plotElement);
            Element = grid;

            if (historical)
            {
                _ctl.UserInputProcessor.UserActionResponses.Clear();
                _ctl.UserInputProcessor.UserActionResponses.Add(new MouseDragZoomRectangle(StandardMouseButtons.Left));
                ZoomOutAllRequested += ZoomOutAll;
            }
            else
            {
                _ctl.UserInputProcessor.Disable();
            }

            Plot p = _plot;
            p.YLabel("Diameter (mm)");
            p.XLabel("Time");

            // Caution bands (upper..OOS high, OOS low..lower), added first so they sit behind everything.
            _bandHigh = p.Add.VerticalSpan(1.80, 1.80);
            _bandLow = p.Add.VerticalSpan(1.70, 1.70);
            foreach (VerticalSpan b in new[] { _bandHigh, _bandLow })
            {
                b.FillStyle.Color = Colors.Orange.WithAlpha(0.30);
                b.LineStyle.Width = 0;
                b.IsVisible = false;
            }

            Color[] cols = { new Color(0, 153, 255), new Color(0, 255, 153) };
            string[] names = { "X Diameter", "Y Diameter" };
            for (int a = 0; a < 2; a++)
            {
                SignalXY s = p.Add.SignalXY(_xs[a], _ys[a], cols[a]);
                s.LegendText = names[a];
                s.LineWidth = 1;
                s.MaxRenderIndex = 0;          // one off-scale point until data arrives; stays in the legend
                _ys[a][0] = -1;
                _curves[a] = s;
            }

            // Limit lines after the curves so they draw on top.
            _nominal = p.Add.HorizontalLine(1.75, 2, new Color(64, 191, 67)); _nominal.LegendText = "Nominal Diameter";
            _upper = p.Add.HorizontalLine(1.80, 2, Colors.Red); _upper.LegendText = "Upper Limit";
            _lower = p.Add.HorizontalLine(1.70, 2, Colors.Red); _lower.LegendText = "Lower Limit";
            foreach (HorizontalLine hl in new[] { _nominal, _upper, _lower }) { hl.EnableAutoscale = false; hl.LabelText = ""; }

            // Ovality on the right axis (fixed limits, so it never triggers an autoscale re-render).
            _ovCurve = p.Add.SignalXY(_oxs, _oys, OvColor);
            _ovCurve.Axes.YAxis = p.Axes.Right;
            _ovCurve.LineWidth = 1;
            _ovCurve.MaxRenderIndex = 0;
            _oys[0] = -1;
            _ovLimitLine = p.Add.HorizontalLine(0.05, 1.5f, OvColor);
            _ovLimitLine.Axes.YAxis = p.Axes.Right;
            _ovLimitLine.LinePattern = LinePattern.Dashed;
            _ovLimitLine.EnableAutoscale = false;
            _ovLimitLine.LabelText = "";
            p.Axes.SetLimitsY(0, _ovAxisMax, p.Axes.Right);
            BuildOvalityTicks();
            ApplyOvalityVisible(refresh: false);
            OvalityVisibleChanged += () => ApplyOvalityVisible(refresh: true);

            p.HideLegend();           // drawn in the WPF header row instead
            p.FigureBackground.Color = Colors.White;
            p.Axes.SetLimits(0, RealtimeWindowSec, _yMin, _yMax);
            p.Axes.Bottom.TickGenerator = new NumericManual();   // no labels until there is data
        }

        private readonly FrameworkElement _plotElement;

        /// <summary>One row: legend at the far left (last entry: the ovality toggle), title centred over the plot.</summary>
        private FrameworkElement BuildHeader(string title)
        {
            var row = new System.Windows.Controls.Grid { Margin = new Thickness(60, 2, 8, 0) };
            var legend = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            (string name, byte r, byte g, byte b)[] items =
            {
                ("X Diameter", 0, 153, 255), ("Y Diameter", 0, 255, 153),
                ("Nominal", 64, 191, 67), ("Upper Limit", 255, 0, 0), ("Lower Limit", 255, 0, 0),
            };
            foreach (var it in items)
            {
                var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(it.r, it.g, it.b));
                brush.Freeze();
                legend.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 16, Height = 3, Fill = brush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0)
                });
                legend.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = it.name, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0)
                });
            }
            // "Ovality" entry: click toggles the trace on every chart; dimmed while off.
            var ovBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(OvColor.R, OvColor.G, OvColor.B));
            ovBrush.Freeze();
            var ovContent = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            ovContent.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Width = 16, Height = 3, Fill = ovBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0)
            });
            ovContent.Children.Add(new System.Windows.Controls.TextBlock { Text = "Ovality", FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            var tpl = new System.Windows.Controls.ControlTemplate(typeof(System.Windows.Controls.Primitives.ToggleButton));
            var bd = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
            bd.SetValue(System.Windows.Controls.Border.BackgroundProperty, System.Windows.Media.Brushes.Transparent);
            bd.SetValue(System.Windows.Controls.Border.PaddingProperty, new Thickness(2, 1, 2, 1));
            bd.AppendChild(new FrameworkElementFactory(typeof(System.Windows.Controls.ContentPresenter)));
            tpl.VisualTree = bd;
            _ovToggle = new System.Windows.Controls.Primitives.ToggleButton
            {
                Content = ovContent, Template = tpl, Focusable = false, Cursor = System.Windows.Input.Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center, ToolTip = "Show/hide the ovality |X-Y| trace (right axis)"
            };
            System.Windows.Automation.AutomationProperties.SetName(_ovToggle, "Ovality trace");
            // Checked/Unchecked, not Click: UI Automation Toggle flips IsChecked without raising Click.
            _ovToggle.Checked += (s, e) => SetOvalityVisible(true);
            _ovToggle.Unchecked += (s, e) => SetOvalityVisible(false);
            legend.Children.Add(_ovToggle);

            var caption = new System.Windows.Controls.TextBlock
            {
                Text = title, FontSize = 14, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(caption);
            row.Children.Add(legend);
            return row;
        }

        private readonly VerticalSpan _bandHigh, _bandLow;

        /// <summary>
        /// Ovality limit (mm, NaN = unset): dashed line on the right axis. With a limit the axis is 0..1.5 x limit
        /// (line ~2/3 up); without one 0..max(0.05, observed max x 1.2), growing only (reset per capture).
        /// </summary>
        public void SetOvalityLimit(double limit)
        {
            if (!(limit > 0)) limit = double.NaN;
            double axisMax = OvalityAxisMax(limit);
            if (limit.Equals(_ovLimit) && axisMax == _ovAxisMax) return;
            _ovLimit = limit; _ovAxisMax = axisMax;
            if (!double.IsNaN(limit)) _ovLimitLine.Y = limit;
            BuildOvalityTicks();
            ApplyOvalityVisible(refresh: true);
        }

        /// <summary>
        /// Right axis top for a limit: 1.5 x limit puts the limit line at 2/3 of the plot height. If the nominal line
        /// sits within 4 % of that height (it is at 1/2 with symmetric limits), use 1.25 x (line at 4/5) instead so
        /// the dashed line never hides behind the nominal line.
        /// </summary>
        private double OvalityAxisMax(double limit)
        {
            if (double.IsNaN(limit)) return double.IsNaN(_ovLimit) ? Math.Max(0.05, _ovAxisMax) : 0.05;
            double f = (_nominal.Y - _yMin) / (_yMax - _yMin);
            return Math.Abs(f - 2.0 / 3.0) < 0.04 ? 1.25 * limit : 1.5 * limit;
        }

        private static readonly double[] OvSteps = { 0.005, 0.01, 0.02, 0.025, 0.05, 0.1, 0.2, 0.25, 0.5, 1 };

        private void BuildOvalityTicks()
        {
            double step = OvSteps[OvSteps.Length - 1];
            for (int i = 0; i < OvSteps.Length; i++) if (_ovAxisMax / OvSteps[i] <= 5) { step = OvSteps[i]; break; }
            var gen = new NumericManual();
            string fmt = step < 0.01 ? "0.000" : "0.00";
            for (double v = 0; v <= _ovAxisMax + 1e-9; v += step) gen.AddMajor(v, v.ToString(fmt));
            _ovTicks = gen;
        }

        private static readonly NumericManual NoTicks = new NumericManual();

        /// <summary>Shows/hides the trace, limit line, right axis ticks and label; re-renders from the last frame's data.</summary>
        private void ApplyOvalityVisible(bool refresh)
        {
            bool on = OvalityVisible;
            if (_ovToggle != null)
            {
                _ovToggle.IsChecked = on;
                _ovToggle.Opacity = on ? 1.0 : 0.4;
            }
            _ovCurve.IsVisible = on;
            _ovLimitLine.IsVisible = on && !double.IsNaN(_ovLimit);
            _plot.Axes.Right.TickGenerator = on ? _ovTicks : NoTicks;
            _plot.Axes.Right.Label.Text = on ? "Ovality (mm)" : "";
            _plot.Axes.Right.Label.ForeColor = OvColor;
            _plot.Axes.SetLimitsY(0, _ovAxisMax, _plot.Axes.Right);
            if (!refresh) return;
            if (on) ComputeOvality(_lastN[0], _lastN[1], _lastLo, _lastHi, _lastPx);
            _forceRedraw = true;
            _ctl.Refresh();
        }

        /// <summary>
        /// Ovality points from the curves' current points (x already in plot seconds, range [lo, hi]): per 2-pixel
        /// column |mean of X points - mean of Y points| where both axes have points. O(points), no allocation.
        /// </summary>
        private void ComputeOvality(int nx, int ny, double lo, double hi, int px)
        {
            _lastN[0] = nx; _lastN[1] = ny; _lastLo = lo; _lastHi = hi; _lastPx = px;
            if (!OvalityVisible) return;
            int nb = Math.Min(Math.Max(1, px / 2), MaxPixels);       // one point per 2 px: half the render cost, same look
            int k = 0;
            double omax = 0;
            if (hi > lo && nx > 0 && ny > 0)
            {
                Array.Clear(_bSumX, 0, nb); Array.Clear(_bSumY, 0, nb);
                Array.Clear(_bCntX, 0, nb); Array.Clear(_bCntY, 0, nb);
                double sc = nb / (hi - lo);
                double[] xs = _xs[0], ys = _ys[0];
                for (int i = 0; i < nx; i++)
                {
                    if (double.IsNaN(ys[i])) continue;          // gap break point
                    int b = (int)((xs[i] - lo) * sc);
                    if (b < 0) b = 0; else if (b >= nb) b = nb - 1;
                    _bSumX[b] += ys[i]; _bCntX[b]++;
                }
                xs = _xs[1]; ys = _ys[1];
                for (int i = 0; i < ny; i++)
                {
                    if (double.IsNaN(ys[i])) continue;
                    int b = (int)((xs[i] - lo) * sc);
                    if (b < 0) b = 0; else if (b >= nb) b = nb - 1;
                    _bSumY[b] += ys[i]; _bCntY[b]++;
                }
                double w = 1.0 / sc;
                for (int b = 0; b < nb; b++)
                {
                    if (_bCntX[b] == 0 || _bCntY[b] == 0) continue;
                    _oxs[k] = lo + (b + 0.5) * w;
                    double o = Math.Abs(_bSumX[b] / _bCntX[b] - _bSumY[b] / _bCntY[b]);
                    _oys[k] = o;
                    if (o > omax) omax = o;
                    k++;
                }
            }
            if (k > 1) k = GapBreaks.Insert(_oxs, _oys, k, GapMin(lo, hi, px));   // no line across a gap of either axis
            _ovCurve.MaxRenderIndex = Math.Max(0, k - 1);
            if (k == 0) { _oxs[0] = lo; _oys[0] = -1; }      // nothing visible
            // No limit: the axis grows (only) to keep the trace on screen; ticks rebuilt only then.
            if (double.IsNaN(_ovLimit) && omax * 1.2 > _ovAxisMax)
            {
                _ovAxisMax = omax * 1.2;
                BuildOvalityTicks();
                _plot.Axes.Right.TickGenerator = _ovTicks;
                _plot.Axes.SetLimitsY(0, _ovAxisMax, _plot.Axes.Right);
            }
        }

        /// <summary>
        /// Red limit lines at upper/lower, orange caution bands out to the OOS limits (outUpper/outLower equal to
        /// upper/lower = no band). Y range covers limits and bands with a 0.025 mm margin.
        /// </summary>
        public void SetLimits(double lower, double nominal, double upper, double outLower, double outUpper)
        {
            if (double.IsNaN(lower) || double.IsNaN(upper) || upper <= lower) return;
            _lower.Y = lower; _upper.Y = upper;
            if (!double.IsNaN(nominal)) _nominal.Y = nominal;

            bool hiBand = !double.IsNaN(outUpper) && outUpper > upper, loBand = !double.IsNaN(outLower) && outLower < lower;
            _bandHigh.IsVisible = hiBand; if (hiBand) { _bandHigh.Bottom = upper; _bandHigh.Top = outUpper; }
            _bandLow.IsVisible = loBand; if (loBand) { _bandLow.Bottom = outLower; _bandLow.Top = lower; }

            double yMin = (loBand ? outLower : lower) - 0.025, yMax = (hiBand ? outUpper : upper) + 0.025;
            if (yMin != _yMin || yMax != _yMax) { _yMin = yMin; _yMax = yMax; _forceRedraw = true; }
            // Apply now: without a capture store neither Update method renders, so the chart kept the default
            // 1.675..1.825 range (OOS limits and band edges off-screen) until the first capture.
            _plot.Axes.SetLimitsY(_yMin, _yMax, _plot.Axes.Left);
            if (!double.IsNaN(_ovLimit))
            {
                double axisMax = OvalityAxisMax(_ovLimit);
                if (axisMax != _ovAxisMax) { _ovAxisMax = axisMax; BuildOvalityTicks(); if (OvalityVisible) _plot.Axes.Right.TickGenerator = _ovTicks; }
            }
            _plot.Axes.SetLimitsY(0, _ovAxisMax, _plot.Axes.Right);
            _ctl.Refresh();
        }

        private int Pixels()
        {
            int px = 0;
            try { px = (int)_plot.RenderManager.LastRender.DataRect.Width; } catch { }
            if (px < 50) px = (int)Math.Max(50, Element.ActualWidth - 90);
            return Math.Min(px, MaxPixels);
        }

        private void Attach(CaptureStore store)
        {
            if (ReferenceEquals(store, _store)) return;
            _store = store;
            _zoomed = false;
            _forceRedraw = true;
            _drawnLo = _drawnHi = double.NaN;
            _lastAutoOa = 0;
            for (int a = 0; a < 2; a++) { _curves[a].MaxRenderIndex = 0; _xs[a][0] = 0; _ys[a][0] = -1; }
            _ovCurve.MaxRenderIndex = 0; _oxs[0] = 0; _oys[0] = -1;
            _lastN[0] = _lastN[1] = 0;
            if (double.IsNaN(_ovLimit) && _ovAxisMax != 0.05)
            {
                _ovAxisMax = 0.05;                              // new capture: the no-limit axis starts small again
                BuildOvalityTicks();
                if (OvalityVisible) _plot.Axes.Right.TickGenerator = _ovTicks;
            }
        }

        // ---------------------------------------------------------------------------------------------
        // Realtime: last 5 s, every UI tick.
        // ---------------------------------------------------------------------------------------------

        public void UpdateRealtime(CaptureStore store, double nowOa)
        {
            Attach(store);
            if (store == null) return;
            double lo = nowOa - RealtimeWindowSec / SecPerDay;
            int px = Pixels();
            int n0 = 0, n1 = 0;
            for (int a = 0; a < 2; a++)
            {
                double[] xs = _xs[a];
                int n = store.Realtime(a).Decimate(lo, nowOa, px, xs, _ys[a]);
                for (int i = 0; i < n; i++) xs[i] = (xs[i] - lo) * SecPerDay;
                if (a == 0) n0 = n; else n1 = n;
            }
            FinishCurves(n0, n1, 0, RealtimeWindowSec, px);
            _plot.Axes.SetLimits(0, RealtimeWindowSec, _yMin, _yMax);
            _plot.Axes.SetLimitsY(0, _ovAxisMax, _plot.Axes.Right);
            SetTimeTicks(lo, 0, RealtimeWindowSec);
            _ctl.Refresh();
        }

        // ---------------------------------------------------------------------------------------------
        // Historical: whole capture (follows once a second while capturing) or the user's zoom.
        // Call every UI tick; it only renders when something changed.
        // ---------------------------------------------------------------------------------------------

        public void UpdateHistorical(CaptureStore store, double nowOa, bool capturing)
        {
            Attach(store);
            if (store == null) return;
            double t0 = store.StartOADate;

            AxisLimits lim = _plot.Axes.GetLimits();
            bool userMoved = !double.IsNaN(_drawnLo) &&
                             (Math.Abs(lim.Left - _drawnLo) > 1e-6 || Math.Abs(lim.Right - _drawnHi) > 1e-6);
            if (userMoved) _zoomed = true;

            double lo, hi;
            if (_zoomed)
            {
                if (!userMoved && !_forceRedraw) return;
                lo = lim.Left; hi = lim.Right;
                if (hi <= lo) return;
            }
            else
            {
                bool due = capturing && (nowOa - _lastAutoOa) * SecPerDay >= 1.0;
                if (!due && !_forceRedraw) return;
                if (capturing) _lastAutoOa = nowOa;           // after Stop the view keeps ending at the last update
                lo = 0;
                hi = Math.Max(1.0, (Math.Max(t0, _lastAutoOa) - t0) * SecPerDay + 0.1);
            }
            _forceRedraw = false;

            int px = Pixels();
            double loOa = t0 + lo / SecPerDay, hiOa = t0 + hi / SecPerDay;
            int n0 = 0, n1 = 0;
            for (int a = 0; a < 2; a++)
            {
                double[] xs = _xs[a];
                int n = store.Envelope(a).Decimate(loOa, hiOa, px, xs, _ys[a]);
                for (int i = 0; i < n; i++) xs[i] = (xs[i] - t0) * SecPerDay;
                if (a == 0) n0 = n; else n1 = n;
            }
            // Envelope buckets: per column the midrange of the bucket min/max (approximation, see class remarks).
            FinishCurves(n0, n1, lo, hi, px);
            _plot.Axes.SetLimits(lo, hi, _yMin, _yMax);
            _plot.Axes.SetLimitsY(0, _ovAxisMax, _plot.Axes.Right);
            SetTimeTicks(t0, lo, hi);
            _drawnLo = lo; _drawnHi = hi;
            _ctl.Refresh();
        }

        /// <summary>Break threshold (plot seconds): the configured gap, but never below 2.5 pixel columns.</summary>
        private static double GapMin(double lo, double hi, int px) => Math.Max(GapSeconds, 2.5 * (hi - lo) / Math.Max(1, px));

        /// <summary>
        /// After decimation (x already in plot seconds over [lo, hi]): ovality from the gap-free points, then NaN breaks
        /// across data gaps in both curves, then the render counts. O(points), no allocation.
        /// </summary>
        private void FinishCurves(int n0, int n1, double lo, double hi, int px)
        {
            ComputeOvality(n0, n1, lo, hi, px);
            double gap = GapMin(lo, hi, px);
            for (int a = 0; a < 2; a++)
            {
                int n = GapBreaks.Insert(_xs[a], _ys[a], a == 0 ? n0 : n1, gap);
                _curves[a].MaxRenderIndex = Math.Max(0, n - 1);
                if (n == 0) { _xs[a][0] = 0; _ys[a][0] = -1; }   // keep the legend entry, draw nothing visible
                _lastN[a] = n;
            }
        }

        public void ZoomOutAll()
        {
            if (!_historical) return;
            _zoomed = false;
            _forceRedraw = true;
        }

        // ---------------------------------------------------------------------------------------------
        // Wall-clock HH:mm:ss labels at "nice" whole-second steps; x = seconds since originOa.
        // ---------------------------------------------------------------------------------------------

        private static readonly double[] Steps = { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 10800, 21600, 43200 };

        private void SetTimeTicks(double originOa, double lo, double hi)
        {
            DateTime origin = DateTime.FromOADate(originOa);
            double sod = origin.TimeOfDay.TotalSeconds;            // origin as seconds since its midnight
            double range = hi - lo;
            double step = Steps[Steps.Length - 1];
            for (int i = 0; i < Steps.Length; i++) if (range / Steps[i] <= 8) { step = Steps[i]; break; }

            var gen = new NumericManual();
            double first = Math.Ceiling((sod + lo) / step) * step;
            for (double w = first; w - sod <= hi + 1e-9; w += step)
            {
                double x = w - sod;
                gen.AddMajor(x, origin.Date.AddSeconds(w).ToString("HH:mm:ss"));
                double minor = x - step / 2;
                if (minor >= lo) gen.AddMinor(minor);
            }
            _plot.Axes.Bottom.TickGenerator = gen;
        }
    }
}
