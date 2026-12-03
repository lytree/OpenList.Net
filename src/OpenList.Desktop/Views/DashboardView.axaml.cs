using System.ComponentModel;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using OpenList.Desktop.Localization;
using OpenList.Desktop.ViewModels;
using AvPoint = Avalonia.Point;

namespace OpenList.Desktop.Views;

/// <summary>
/// 主页视图。心跳图在上游是 SVG（20px 网格 + 折线 + 采样点圆），这里用 Canvas 等效绘制；
/// 进程监控（CPU / 内存曲线）同样以 Canvas 绘制。
/// </summary>
public partial class DashboardView : UserControl
{
    public DashboardView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => HookVm();
        // 主题切换（浅色 ↔ 深色）时用新主题配色重绘图表
        ActualThemeVariantChanged += (_, _) =>
            Avalonia.Threading.Dispatcher.UIThread.Post(RedrawAll);
    }

    /// <summary>从当前主题变体解析主题相关画刷（图表配色随主题切换）。</summary>
    private SolidColorBrush ThemeBrush(string key, string fallback)
    {
        if (Application.Current?.TryGetResource(key, ActualThemeVariant, out var value) is true &&
            value is SolidColorBrush brush)
            return brush;
        return new SolidColorBrush(Color.Parse(fallback));
    }

    private DashboardViewModel? Vm => DataContext as DashboardViewModel;

    private void HookVm()
    {
        if (Vm is { } vm)
        {
            vm.PropertyChanged += OnVmPropertyChanged;
            vm.Monitor.PropertyChanged += OnMonitorPropertyChanged;
        }
        RedrawAll();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DashboardViewModel.HeartbeatPoints))
            Avalonia.Threading.Dispatcher.UIThread.Post(RedrawHeartbeat);
    }

    private void OnMonitorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CoreMonitorViewModel.CpuPoints) or nameof(CoreMonitorViewModel.MemPoints))
            Avalonia.Threading.Dispatcher.UIThread.Post(RedrawMonitor);
    }

    private void OnChartSizeChanged(object? sender, SizeChangedEventArgs e) => RedrawAll();

    private void RedrawAll()
    {
        RedrawHeartbeat();
        RedrawMonitor();
    }

    private void RedrawHeartbeat()
    {
        var canvas = this.FindControl<Canvas>("ChartCanvas");
        var points = Vm?.HeartbeatPoints;
        if (canvas is null) return;
        canvas.Children.Clear();

        var w = canvas.Bounds.Width;
        var h = canvas.Bounds.Height;
        if (w <= 0 || h <= 0) return;

        DrawGrid(canvas, w, h);

        if (points is null || points.Count == 0) return;

        var maxMs = Math.Max(50, points.Max(p => p.Ms) * 1.25);
        var stepX = points.Count > 1 ? (w - 14) / (points.Count - 1) : 0;
        var baseline = h - 10;

        AvPoint Map(HeartbeatPoint p) => new(7 + p.Index * stepX, baseline - p.Ms / maxMs * (h - 22));
        var mapped = points.Select(Map).ToList();

        var accent = ThemeBrush("Brush.Accent", "#2C5BFF");
        var danger = ThemeBrush("Brush.Danger", "#DC4348");

        // 面积渐变 + 辉光 + 主线
        AddArea(canvas, mapped, accent, baseline, 0.26);
        AddGlowLine(canvas, mapped, accent);

        // 采样点：静默的小点，异常点用危险色强调
        foreach (var p in points)
        {
            var cx = 7 + p.Index * stepX;
            var cy = baseline - p.Ms / maxMs * (h - 22);
            var r = p.Healthy ? 2.4 : 3.2;
            var dot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Fill = p.Healthy ? accent : danger,
                Opacity = p.Healthy ? 0.65 : 1,
            };
            Canvas.SetLeft(dot, cx - r);
            Canvas.SetTop(dot, cy - r);
            var health = Localizer.Get(p.Healthy ? "dash.heartbeatHealthy" : "dash.heartbeatUnhealthy");
            ToolTip.SetTip(dot, $"{p.Time} · {p.Ms} ms · {health}");
            canvas.Children.Add(dot);
        }

        // 末点光晕
        var last = mapped[^1];
        var lastHealthy = points[^1].Healthy;
        AddHalo(canvas, last, lastHealthy ? accent : danger, 15, 0.18);
        var head = new Ellipse { Width = 7, Height = 7, Fill = lastHealthy ? accent : danger };
        Canvas.SetLeft(head, last.X - 3.5);
        Canvas.SetTop(head, last.Y - 3.5);
        canvas.Children.Add(head);
    }

    private void RedrawMonitor()
    {
        var vm = Vm?.Monitor;
        if (vm is null) return;
        DrawMetricSeries(this.FindControl<Canvas>("CpuCanvas"), vm.CpuPoints,
            ThemeBrush("Brush.Accent", "#2C5BFF"), min => Math.Max(10, min));
        DrawMetricSeries(this.FindControl<Canvas>("MemCanvas"), vm.MemPoints,
            ThemeBrush("Brush.Indigo", "#5B5BD6"), min => Math.Max(1, min));
    }

    /// <summary>绘制一条监控曲线（网格 + 面积渐变 + 折线 + 末点光晕，带 ToolTip）。</summary>
    private void DrawMetricSeries(Canvas? canvas, IReadOnlyList<MetricPoint> points,
        SolidColorBrush lineBrush, Func<double, double> ensureMin)
    {
        if (canvas is null) return;
        canvas.Children.Clear();

        var w = canvas.Bounds.Width;
        var h = canvas.Bounds.Height;
        if (w <= 0 || h <= 0) return;

        DrawGrid(canvas, w, h);
        if (points.Count == 0) return;

        var max = ensureMin(points.Max(p => p.Value) * 1.25);
        var stepX = points.Count > 1 ? (w - 14) / (points.Count - 1) : 0;
        var baseline = h - 10;
        AvPoint Map(MetricPoint p) => new(7 + p.Index * stepX, baseline - p.Value / max * (h - 22));
        var mapped = points.Select(Map).ToList();

        AddArea(canvas, mapped, lineBrush, baseline, 0.22);
        AddGlowLine(canvas, mapped, lineBrush);

        var last = mapped[^1];
        AddHalo(canvas, last, lineBrush, 14, 0.2);
        var dot = new Ellipse { Width = 6, Height = 6, Fill = lineBrush };
        Canvas.SetLeft(dot, last.X - 3);
        Canvas.SetTop(dot, last.Y - 3);
        ToolTip.SetTip(dot, $"{points[^1].Time} · {points[^1].Value:F1}");
        canvas.Children.Add(dot);
    }

    /// <summary>基线以下的区域填充（顶部为线色，底部淡出）。</summary>
    private static void AddArea(Canvas canvas, IReadOnlyList<AvPoint> pts, SolidColorBrush lineBrush,
        double baseline, double topAlpha)
    {
        if (pts.Count == 0) return;

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(pts[0], isFilled: true);
            for (var i = 1; i < pts.Count; i++)
                ctx.LineTo(pts[i]);
            ctx.LineTo(new AvPoint(pts[^1].X, baseline));
            ctx.LineTo(new AvPoint(pts[0].X, baseline));
            ctx.EndFigure(true);
        }

        var c = lineBrush.Color;
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb((byte)(255 * topAlpha), c.R, c.G, c.B), 0),
                new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1),
            },
        };

        canvas.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = geometry,
            Fill = brush,
        });
    }

    /// <summary>主线 + 一层朦胧的辉光，让数据线在纸面/夜面上都有存在感。</summary>
    private static void AddGlowLine(Canvas canvas, IReadOnlyList<AvPoint> pts, SolidColorBrush lineBrush)
    {
        if (pts.Count < 2) return;

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(pts[0], isFilled: false);
            for (var i = 1; i < pts.Count; i++)
                ctx.LineTo(pts[i]);
            ctx.EndFigure(false);
        }

        canvas.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = geometry,
            Stroke = lineBrush,
            StrokeThickness = 7,
            StrokeJoin = PenLineJoin.Round,
            Opacity = 0.14,
        });
        canvas.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = geometry,
            Stroke = lineBrush,
            StrokeThickness = 2.2,
            StrokeJoin = PenLineJoin.Round,
        });
    }

    private static void AddHalo(Canvas canvas, AvPoint center, SolidColorBrush brush, double size, double opacity)
    {
        var halo = new Ellipse { Width = size, Height = size, Fill = brush, Opacity = opacity };
        Canvas.SetLeft(halo, center.X - size / 2);
        Canvas.SetTop(halo, center.Y - size / 2);
        canvas.Children.Add(halo);
    }

    /// <summary>水平虚线网格：只保留横向参考线，避免把图表切成棋盘。</summary>
    private void DrawGrid(Canvas canvas, double w, double h)
    {
        var gridBrush = ThemeBrush("Brush.ChartGrid", "#12000000");
        var dash = new AvaloniaList<double> { 2, 6 };

        for (var i = 1; i <= 4; i++)
        {
            var y = h * i / 5;
            canvas.Children.Add(new Line
            {
                StartPoint = new AvPoint(0, y),
                EndPoint = new AvPoint(w, y),
                Stroke = gridBrush,
                StrokeThickness = 1,
                StrokeDashArray = dash,
            });
        }
    }
}
