using System;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace PeripheralBattery;

/// <summary>
/// 270° 马蹄形圆弧电量表盘（参考 Apple Watch / iOS 电量组件风格）：
/// - 圆弧从左下（135°）顺时针扫到右下（405°），底部留出 90° 缺口放百分比数字；
/// - 颜色随电量变化：绿色（&gt; 50%）&gt; 琥珀色（阈值 ~ 50%）&gt; 红色（&lt;= 阈值）；
/// - 充电时在圆弧正上方（12 点钟方向）叠加带镂空描边的闪电图标；
/// - 圆弧正中央显示设备类型图标。
/// </summary>
internal sealed class BatteryArcGauge
{
    public static readonly Windows.UI.Color GreenColor = Windows.UI.Color.FromArgb(255, 48, 209, 88);   // #30D158
    public static readonly Windows.UI.Color AmberColor = Windows.UI.Color.FromArgb(255, 255, 159, 10);  // #FF9F0A
    public static readonly Windows.UI.Color RedColor = Windows.UI.Color.FromArgb(255, 255, 69, 58);     // #FF453A

    private const double StartAngleDeg = 135.0;
    private const double TotalSweepDeg = 270.0;

    private readonly double _diameter;
    private readonly double _strokeThickness;
    private readonly double _iconFontSize;
    private readonly double _radius;
    private readonly double _cx;
    private readonly double _cy;

    private readonly XamlPath _trackPath;
    private readonly XamlPath _valuePath;
    private readonly FontIcon _centerIcon;
    private readonly TranslateTransform _iconTransform = new();
    private readonly TextBlock _percentText;
    private readonly Grid _boltHost;
    private readonly XamlPath _boltHalo;
    private readonly XamlPath _boltFill;

    private readonly SolidColorBrush _valueBrush = new(GreenColor);
    private readonly SolidColorBrush _boltFillBrush = new(GreenColor);
    private readonly SolidColorBrush _boltHaloBrush = new(Windows.UI.Color.FromArgb(255, 28, 28, 30));

    public BatteryArcGauge(
        double diameter,
        double strokeThickness,
        double iconFontSize,
        double percentFontSize,
        Brush textBrush,
        Brush trackBrush)
    {
        _diameter = diameter;
        _strokeThickness = strokeThickness;
        _iconFontSize = iconFontSize;

        // 顶部留出少量余量给闪电尖端，防止被裁切
        var inset = strokeThickness / 2.0 + 2.0;
        _radius = Math.Max(4, diameter / 2.0 - inset);
        _cx = diameter / 2.0;
        _cy = diameter / 2.0 + 0.5;

        _trackPath = new XamlPath
        {
            Width = diameter,
            Height = diameter,
            Stretch = Stretch.None,
            Stroke = trackBrush,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = BuildArcGeometry(_cx, _cy, _radius, StartAngleDeg, TotalSweepDeg),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _valuePath = new XamlPath
        {
            Width = diameter,
            Height = diameter,
            Stretch = Stretch.None,
            Stroke = _valueBrush,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = BuildArcGeometry(_cx, _cy, _radius, StartAngleDeg, TotalSweepDeg),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _centerIcon = new FontIcon
        {
            Glyph = "\uE83F",
            FontSize = iconFontSize,
            Foreground = textBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            UseLayoutRounding = false,
            RenderTransform = _iconTransform,
        };
        ApplyIconOpticalOffset("\uE83F");

        _percentText = new TextBlock
        {
            Text = "—",
            FontSize = percentFontSize,
            FontWeight = FontWeights.SemiBold,
            Foreground = textBrush,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, diameter <= 38 ? -1 : 0),
        };

        // 12 点钟方向的充电闪电（双层矢量 Path：底下一层用背景色加粗描边做镂空效果，上面一层填亮绿色）
        var boltHeight = Math.Max(9.5, strokeThickness * 2.15);
        var boltWidth = boltHeight * (12.0 / 14.0);
        var boltTop = Math.Max(0, (_cy - _radius) - boltHeight / 2.0);

        _boltHalo = new XamlPath
        {
            Width = boltWidth,
            Height = boltHeight,
            Stretch = Stretch.None,
            Data = BuildBoltGeometry(boltWidth, boltHeight),
            Fill = _boltHaloBrush,
            Stroke = _boltHaloBrush,
            StrokeThickness = Math.Max(2.0, strokeThickness * 0.45),
            StrokeLineJoin = PenLineJoin.Round,
        };

        _boltFill = new XamlPath
        {
            Width = boltWidth,
            Height = boltHeight,
            Stretch = Stretch.None,
            Data = BuildBoltGeometry(boltWidth, boltHeight),
            Fill = _boltFillBrush,
        };

        _boltHost = new Grid
        {
            Width = boltWidth,
            Height = boltHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, boltTop, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        _boltHost.Children.Add(_boltHalo);
        _boltHost.Children.Add(_boltFill);

        // Root 宽度与圆弧 Path 严格一致（均为 diameter），避免 125%/175% DPI 下因 +4 产生奇偶像素半像素偏移
        Root = new Grid
        {
            Width = diameter,
            Height = diameter,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Root.Children.Add(_trackPath);
        Root.Children.Add(_valuePath);
        Root.Children.Add(_boltHost);
        Root.Children.Add(_centerIcon);
        Root.Children.Add(_percentText);
    }

    public Grid Root { get; }

    /// <summary>按电量与阈值计算圆弧颜色：绿色 &gt; 琥珀色 &gt; 红色。</summary>
    public static Windows.UI.Color EvaluateArcColor(DeviceBattery? device, int threshold)
    {
        if (device?.Level is not { } level)
        {
            return Windows.UI.Color.FromArgb(140, 150, 150, 150);
        }

        if (level <= threshold) return RedColor;

        var amberCeiling = Math.Max(50, threshold + 15);
        if (level <= amberCeiling) return AmberColor;

        return GreenColor;
    }

    public void SetHaloColor(Windows.UI.Color haloColor)
    {
        _boltHaloBrush.Color = haloColor;
    }

    public void Update(DeviceBattery? device, int threshold, bool useTypeIcons, string fallbackGlyph)
    {
        if (device is null)
        {
            _centerIcon.Glyph = fallbackGlyph;
            ApplyIconOpticalOffset(fallbackGlyph);
            _percentText.Text = "—";
            _valuePath.Opacity = 0;
            _boltHost.Visibility = Visibility.Collapsed;
            return;
        }

        var glyph = useTypeIcons ? device.Glyph : fallbackGlyph;
        _centerIcon.Glyph = glyph;
        ApplyIconOpticalOffset(glyph);
        _percentText.Text = device.LevelText;

        var arcColor = EvaluateArcColor(device, threshold);
        _valueBrush.Color = arcColor;
        _boltFillBrush.Color = GreenColor;

        if (device.Level is { } lv && lv > 0)
        {
            var fraction = Math.Clamp(lv / 100.0, 0.02, 1.0);
            _valuePath.Opacity = 1;
            _valuePath.Data = BuildArcGeometry(_cx, _cy, _radius, StartAngleDeg, TotalSweepDeg * fraction);
        }
        else if (device.Level == 0)
        {
            _valuePath.Opacity = 1;
            _valuePath.Data = BuildArcGeometry(_cx, _cy, _radius, StartAngleDeg, TotalSweepDeg * 0.015);
        }
        else
        {
            _valuePath.Opacity = 0;
        }

        _boltHost.Visibility = device.Charging == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private static PathGeometry BuildArcGeometry(double cx, double cy, double r, double startDeg, double sweepDeg)
    {
        var clampedSweep = Math.Clamp(sweepDeg, 0.5, 359.9);
        var startRad = startDeg * Math.PI / 180.0;
        var endRad = (startDeg + clampedSweep) * Math.PI / 180.0;

        var startPt = new Windows.Foundation.Point(
            cx + r * Math.Cos(startRad),
            cy + r * Math.Sin(startRad));
        var endPt = new Windows.Foundation.Point(
            cx + r * Math.Cos(endRad),
            cy + r * Math.Sin(endRad));

        var arc = new ArcSegment
        {
            Point = endPt,
            Size = new Windows.Foundation.Size(r, r),
            IsLargeArc = clampedSweep > 180.0,
            SweepDirection = SweepDirection.Clockwise,
        };

        var figure = new PathFigure
        {
            StartPoint = startPt,
            IsClosed = false,
            IsFilled = false,
        };
        figure.Segments.Add(arc);

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static PathGeometry BuildBoltGeometry(double w, double h)
    {
        Windows.Foundation.Point Pt(double nx, double ny) =>
            new(nx / 12.0 * w, ny / 14.0 * h);

        var figure = new PathFigure
        {
            StartPoint = Pt(7.3, 0.4),
            IsClosed = true,
            IsFilled = true,
        };

        var poly = new PolyLineSegment();
        poly.Points.Add(Pt(1.4, 7.8));
        poly.Points.Add(Pt(5.5, 7.8));
        poly.Points.Add(Pt(4.4, 13.6));
        poly.Points.Add(Pt(10.6, 5.9));
        poly.Points.Add(Pt(6.5, 5.9));
        figure.Segments.Add(poly);

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    /// <summary>
    /// 针对 Segoe Fluent Icons（16×16 设计网格）各外设字形的真实墨迹边界做亚像素光学中心补偿：
    /// - 基准上移（baseY）：为底部 90° 缺口处的百分比文字留出呼吸空间（适配耳机 \uE7F6 等底部重心偏低的高图标）；
    /// - 鼠标（\uE962）：字形墨迹横向占 [2, 13]/16（中心在 7.5/16，天然左偏 3.125% Em），向右补偿并微调下移；
    /// - 手柄（\uE7FC）/ 键盘（\uE765）：字形墨迹纵向仅占 [2, 13]/16（扁平且偏上），大幅回落使其视觉落在圆环正中；
    /// - 手机（\uE8EA）：纵向满高 [0, 16]/16，与鼠标保持相近纵向高度；
    /// - 电池兜底（\uE83F）：右侧带正极凸起（横向占 [2, 15]/16，天然右偏 3.125% Em）且纵向扁平，向左并向下回落补偿。
    /// </summary>
    private void ApplyIconOpticalOffset(string glyph)
    {
        var baseY = -_diameter * 0.038;

        var (dxEm, dyEm) = glyph switch
        {
            "\uE962" => (0.042, 0.015),    // Mouse：右移 ~0.9 DIP（~1.1px @125%），微调下移
            "\uE7FC" => (0.008, 0.115),    // Gamepad：下移 ~2.4 DIP（~3.0px @125%），消除偏高感
            "\uE765" => (0.000, 0.115),    // Keyboard：下移 ~2.4 DIP（~3.0px @125%），消除偏高感
            "\uE7F6" => (0.000, 0.000),    // Headset：字形横向完全对称，纵向保持最佳呼吸间距
            "\uE8EA" => (0.000, 0.015),    // Phone：纵向满高图标，轻微下移对齐视觉中心
            "\uE83F" => (-0.031, 0.085),   // Battery：抵消右侧正极凸起并下移扁平机身
            _ => (0.000, 0.020),
        };

        _iconTransform.X = _iconFontSize * dxEm;
        _iconTransform.Y = baseY + _iconFontSize * dyEm;
    }
}
