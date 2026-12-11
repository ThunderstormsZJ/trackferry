using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TrackFerry.Desktop.Design;
using Windows.Foundation;
using Windows.UI;

namespace TrackFerry.Desktop.Controls;

/// <summary>
/// 60fps 电影级全舞台音频频谱可视化引擎：
/// - Mode 0: 极光流体波（4 层平滑三次贝塞尔极光绸带 + 24 颗随鼓点上浮的发光能量微尘）
/// - Mode 1: 双翼声浪（中心镜像对称展开 64 段立体声浪柱 + 顶部连贯流光包络线 + 水面微倒影）
/// - Mode 2: 赛博镜面柱（64 段青碧→鎏金→暖桃三色渐变柱 + 独立物理重力峰值浮标 + 36% 水面镜像倒影）
/// - Mode 3: 360° 星环光晕（72 段双层霓虹径向光环 + 外端重力峰值星点）
/// - Mode 4: 关闭
/// </summary>
public sealed class AudioSpectrumView : UserControl
{
    private const int BarCount = 64;
    private const int RadialCount = 72;
    private const int ParticleCount = 24;

    private readonly Canvas _canvas;
    private readonly float[] _raw = new float[72];
    private readonly float[] _smooth = new float[72];
    private readonly float[] _peaks = new float[72];
    private readonly float[] _peakVel = new float[72];
    private readonly double[] _pX = new double[ParticleCount];
    private readonly double[] _pY = new double[ParticleCount];
    private readonly double[] _pSpd = new double[ParticleCount];
    private readonly double[] _pSize = new double[ParticleCount];
    private double _phase;

    internal int Mode { get; set; } // 0=Aurora, 1=Wings, 2=MirrorBars, 3=Halo, 4=Off
    public bool IsRadialHost { get; set; }
    public double InnerRadius { get; set; } = 152;
    internal TrackFerryPalette Palette { get; set; } = DesignTokens.ForPreset(ThemePreset.Mist);

    public AudioSpectrumView()
    {
        _canvas = new Canvas { IsHitTestVisible = false };
        Content = _canvas;

        for (var i = 0; i < ParticleCount; i++)
        {
            _pX[i] = (i + 0.5) / ParticleCount;
            _pY[i] = Random.Shared.NextDouble();
            _pSpd[i] = 0.16 + Random.Shared.NextDouble() * 0.28;
            _pSize[i] = 2.0 + Random.Shared.NextDouble() * 3.0;
        }
    }

    public void Clear() => _canvas.Children.Clear();

    internal void Tick(bool isPlaying, Func<float[], bool> tryReadSpectrum, double dt = 0.016)
    {
        if (Mode == 4)
        {
            if (_canvas.Children.Count > 0) _canvas.Children.Clear();
            return;
        }

        // Radial 仅在 Mode 3 显示；宽幅舞台在 Mode 0/1/2 显示（Mode 3 也在底部辅以轻薄极光底波）
        if (IsRadialHost && Mode != 3)
        {
            if (_canvas.Children.Count > 0) _canvas.Children.Clear();
            return;
        }

        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 24 || h < 20) return;

        var hasReal = isPlaying && tryReadSpectrum(_raw);
        _phase += isPlaying ? dt * 5.2 : dt * 0.7;

        var n = Mode == 3 ? RadialCount : BarCount;
        double bassEnergy = 0;
        for (var i = 0; i < n; i++)
        {
            float target;
            if (!isPlaying)
            {
                target = 0.03f;
            }
            else if (hasReal && _raw[i % _raw.Length] > 0.015f)
            {
                target = Math.Clamp(_raw[i % _raw.Length], 0.04f, 1.0f);
            }
            else
            {
                var norm = i / (double)Math.Max(1, n - 1);
                var beat = Math.Pow(Math.Max(0, Math.Sin(_phase * 1.45)), 3.2) * Math.Exp(-norm * 2.8) * 0.78;
                var mid = (Math.Sin(_phase * 2.1 + i * 0.24) * 0.5 + 0.5) * Math.Sin(norm * Math.PI) * 0.62;
                var hi = (Math.Cos(_phase * 3.4 - i * 0.46) * 0.5 + 0.5) * norm * 0.42;
                var sub = (Math.Sin(_phase * 0.9 + i * 0.12) * 0.5 + 0.5) * 0.24;
                target = (float)Math.Clamp(beat + mid + hi + sub, 0.05, 0.99);
            }

            var alpha = target > _smooth[i] ? 0.42f : 0.14f;
            _smooth[i] += (target - _smooth[i]) * alpha;

            if (i < 8) bassEnergy += _smooth[i];

            if (_smooth[i] >= _peaks[i])
            {
                _peaks[i] = _smooth[i];
                _peakVel[i] = 0f;
            }
            else
            {
                _peakVel[i] += (float)(dt * 1.45);
                _peaks[i] = Math.Max(_smooth[i], _peaks[i] - _peakVel[i] * (float)dt);
            }
        }
        bassEnergy /= 8.0;

        _canvas.Children.Clear();

        var teal = Palette.IsDark ? Color.FromArgb(255, 72, 214, 226) : Color.FromArgb(255, 36, 132, 146);
        var gold = Palette.IsDark ? Color.FromArgb(255, 248, 206, 108) : Color.FromArgb(255, 212, 152, 72);
        var peach = Palette.IsDark ? Color.FromArgb(255, 255, 166, 134) : Color.FromArgb(255, 224, 124, 92);

        if (IsRadialHost)
        {
            RenderHaloRing(w, h, teal, gold, peach, bassEnergy);
            return;
        }

        switch (Mode)
        {
            case 0:
                RenderAuroraRibbons(w, h, teal, gold, peach, isPlaying, bassEnergy, dt);
                break;
            case 1:
                RenderSymmetricWings(w, h, teal, gold, peach);
                break;
            case 2:
                RenderCyberMirrorBars(w, h, teal, gold, peach, bassEnergy);
                break;
            case 3:
                // 星环模式下，底部仍辅以轻薄柔和的单层极光底波，让纯词/双栏底部都有呼吸感
                DrawSmoothWaveLayer(w, h, 0.4, 0.52, 0.22, teal, peach, 140, 1.6);
                break;
        }
    }

    private void RenderAuroraRibbons(double w, double h, Color teal, Color gold, Color peach, bool isPlaying, double bassEnergy, double dt)
    {
        // 4 层错频极光流体绸带
        DrawSmoothWaveLayer(w, h, 0.0, 0.98, 0.40, teal, peach, 235, 2.2);
        DrawSmoothWaveLayer(w, h, 1.5, 0.78, 0.28, gold, teal, 175, 1.6);
        DrawSmoothWaveLayer(w, h, 3.0, 0.62, 0.22, peach, gold, 135, 1.3);
        DrawSmoothWaveLayer(w, h, 4.4, 0.42, 0.16, teal, gold, 95, 1.0);

        // 24 颗随音乐鼓点缓缓上升的发光能量微尘
        for (var i = 0; i < ParticleCount; i++)
        {
            if (isPlaying)
            {
                _pY[i] -= dt * _pSpd[i] * (0.65 + bassEnergy * 1.4);
                if (_pY[i] < 0)
                {
                    _pY[i] = 1.0;
                    _pX[i] = 0.05 + Random.Shared.NextDouble() * 0.9;
                }
            }
            var alpha = (byte)(Math.Sin(_pY[i] * Math.PI) * (isPlaying ? 185 : 55));
            var c = i % 2 == 0 ? gold : teal;
            var sz = _pSize[i] * (0.85 + bassEnergy * 0.55);
            var dot = new Ellipse
            {
                Width = sz,
                Height = sz,
                Fill = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B))
            };
            Canvas.SetLeft(dot, _pX[i] * w + Math.Sin(_phase + i) * 6.0);
            Canvas.SetTop(dot, _pY[i] * (h - 10));
            _canvas.Children.Add(dot);
        }
    }

    private void DrawSmoothWaveLayer(
        double w, double h, double phaseShift, double ampScale, double fillAlphaFactor,
        Color leftColor, Color rightColor, byte strokeAlpha, double strokeW)
    {
        const int ptsCount = 28;
        var pts = new Point[ptsCount];
        var baseY = h - 2;
        var maxAmp = (h - 10) * ampScale;

        for (var i = 0; i < ptsCount; i++)
        {
            var t = i / (double)(ptsCount - 1);
            var env = Math.Pow(Math.Sin(t * Math.PI), 0.85);
            var idx = (int)Math.Clamp(t * (BarCount - 1), 0, BarCount - 1);
            var energy = _smooth[idx] * 0.76 + (Math.Sin(_phase * 1.5 + t * 8.0 + phaseShift) * 0.5 + 0.5) * 0.24;
            var y = baseY - Math.Max(2.0, energy * env * maxAmp);
            pts[i] = new Point(t * w, y);
        }

        var strokeFig = new PathFigure { StartPoint = pts[0], IsClosed = false };
        var fillFig = new PathFigure { StartPoint = new Point(0, baseY), IsClosed = true };
        fillFig.Segments.Add(new LineSegment { Point = pts[0] });

        for (var i = 0; i < ptsCount - 1; i++)
        {
            var p0 = i > 0 ? pts[i - 1] : pts[i];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = i + 2 < ptsCount ? pts[i + 2] : p2;

            var cp1 = new Point(p1.X + (p2.X - p0.X) / 6.0, p1.Y + (p2.Y - p0.Y) / 6.0);
            var cp2 = new Point(p2.X - (p3.X - p1.X) / 6.0, p2.Y - (p3.Y - p1.Y) / 6.0);
            strokeFig.Segments.Add(new BezierSegment { Point1 = cp1, Point2 = cp2, Point3 = p2 });
            fillFig.Segments.Add(new BezierSegment { Point1 = cp1, Point2 = cp2, Point3 = p2 });
        }
        fillFig.Segments.Add(new LineSegment { Point = new Point(w, baseY) });

        var fillGeom = new PathGeometry();
        fillGeom.Figures.Add(fillFig);
        var fillBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        fillBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(255 * fillAlphaFactor), leftColor.R, leftColor.G, leftColor.B), Offset = 0.0 });
        fillBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(220 * fillAlphaFactor), rightColor.R, rightColor.G, rightColor.B), Offset = 0.6 });
        fillBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, rightColor.R, rightColor.G, rightColor.B), Offset = 1.0 });
        _canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = fillGeom, Fill = fillBrush });

        var strokeGeom = new PathGeometry();
        strokeGeom.Figures.Add(strokeFig);
        var strokeBrush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        strokeBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(strokeAlpha, leftColor.R, leftColor.G, leftColor.B), Offset = 0.0 });
        strokeBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(strokeAlpha, rightColor.R, rightColor.G, rightColor.B), Offset = 1.0 });
        _canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = strokeGeom, Stroke = strokeBrush, StrokeThickness = strokeW, StrokeLineJoin = PenLineJoin.Round });
    }

    private void RenderSymmetricWings(double w, double h, Color teal, Color gold, Color peach)
    {
        // 从中心向左右对称展开的 64 段双翼立体声浪
        const int half = 32;
        var cx = w * 0.5;
        var halfW = w * 0.48;
        var step = halfW / half;
        var barW = Math.Max(2.6, step * 0.54);
        var horizon = h * 0.74;
        var maxUp = horizon - 10;
        var maxRef = h - horizon - 3;

        var leftTopPts = new PointCollection();
        var rightTopPts = new PointCollection();

        for (var i = 0; i < half; i++)
        {
            var t = i / (double)(half - 1);
            var env = 1.0 - t * 0.32;
            var energy = _smooth[i * 2] * env;
            var barH = Math.Max(4.0, energy * maxUp);
            var refH = Math.Max(2.0, energy * maxRef);
            var c = t < 0.5 ? LerpColor(gold, teal, t * 2.0) : LerpColor(teal, peach, (t - 0.5) * 2.0);

            var grad = new LinearGradientBrush { StartPoint = new Point(0.5, 1), EndPoint = new Point(0.5, 0) };
            grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(145, teal.R, teal.G, teal.B), Offset = 0.0 });
            grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(245, c.R, c.G, c.B), Offset = 1.0 });

            var xRight = cx + i * step + 2;
            var xLeft = cx - (i + 1) * step - 2;
            var topY = horizon - barH;

            rightTopPts.Add(new Point(xRight + barW * 0.5, topY - 3));
            leftTopPts.Insert(0, new Point(xLeft + barW * 0.5, topY - 3));

            foreach (var x in new[] { xLeft, xRight })
            {
                var up = new Rectangle { Width = barW, Height = barH, RadiusX = barW * 0.45, RadiusY = barW * 0.45, Fill = grad };
                Canvas.SetLeft(up, x);
                Canvas.SetTop(up, topY);
                _canvas.Children.Add(up);

                var dn = new Rectangle { Width = barW, Height = refH, RadiusX = barW * 0.45, RadiusY = barW * 0.45, Fill = new SolidColorBrush(Color.FromArgb(72, c.R, c.G, c.B)) };
                Canvas.SetLeft(dn, x);
                Canvas.SetTop(dn, horizon + 2);
                _canvas.Children.Add(dn);
            }
        }

        // 顶部连贯流光包络线
        var allPts = new PointCollection();
        foreach (var pt in leftTopPts) allPts.Add(pt);
        foreach (var pt in rightTopPts) allPts.Add(pt);
        var envGrad = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        envGrad.GradientStops.Add(new GradientStop { Color = peach, Offset = 0.0 });
        envGrad.GradientStops.Add(new GradientStop { Color = gold, Offset = 0.5 });
        envGrad.GradientStops.Add(new GradientStop { Color = peach, Offset = 1.0 });
        _canvas.Children.Add(new Polyline { Points = allPts, Stroke = envGrad, StrokeThickness = 1.8, StrokeLineJoin = PenLineJoin.Round });
    }

    private void RenderCyberMirrorBars(double w, double h, Color teal, Color gold, Color peach, double bassEnergy)
    {
        var horizon = h * 0.70;
        var maxUp = horizon - 8;
        var maxRef = h - horizon - 2;
        var step = w / BarCount;
        var barW = Math.Max(2.6, step * 0.58);

        // 随低频呼吸的地平辉光细线
        var glowBrush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        glowBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, teal.R, teal.G, teal.B), Offset = 0.0 });
        glowBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb((byte)(110 + bassEnergy * 110), gold.R, gold.G, gold.B), Offset = 0.5 });
        glowBrush.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, peach.R, peach.G, peach.B), Offset = 1.0 });
        var baseLine = new Rectangle { Width = w, Height = 1.5, Fill = glowBrush };
        Canvas.SetTop(baseLine, horizon);
        _canvas.Children.Add(baseLine);

        for (var i = 0; i < BarCount; i++)
        {
            var t = i / (double)(BarCount - 1);
            var barColor = t < 0.5 ? LerpColor(teal, gold, t * 2.0) : LerpColor(gold, peach, (t - 0.5) * 2.0);
            var barH = Math.Max(3.0, _smooth[i] * maxUp);
            var peakY = horizon - Math.Max(6.0, _peaks[i] * maxUp) - 3.0;
            var left = i * step + (step - barW) * 0.5;

            var upGrad = new LinearGradientBrush { StartPoint = new Point(0.5, 1), EndPoint = new Point(0.5, 0) };
            upGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(165, teal.R, teal.G, teal.B), Offset = 0.0 });
            upGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(250, barColor.R, barColor.G, barColor.B), Offset = 1.0 });

            var upBar = new Rectangle { Width = barW, Height = barH, RadiusX = barW * 0.45, RadiusY = barW * 0.45, Fill = upGrad };
            Canvas.SetLeft(upBar, left);
            Canvas.SetTop(upBar, horizon - barH);
            _canvas.Children.Add(upBar);

            var cap = new Rectangle { Width = barW, Height = 2.4, RadiusX = 1.2, RadiusY = 1.2, Fill = new SolidColorBrush(Color.FromArgb(245, peach.R, peach.G, peach.B)) };
            Canvas.SetLeft(cap, left);
            Canvas.SetTop(cap, Math.Max(1.0, peakY));
            _canvas.Children.Add(cap);

            var refH = Math.Max(2.0, _smooth[i] * maxRef);
            var refBar = new Rectangle { Width = barW, Height = refH, RadiusX = barW * 0.45, RadiusY = barW * 0.45, Fill = new SolidColorBrush(Color.FromArgb(84, barColor.R, barColor.G, barColor.B)) };
            Canvas.SetLeft(refBar, left);
            Canvas.SetTop(refBar, horizon + 2.0);
            _canvas.Children.Add(refBar);
        }
    }

    private void RenderHaloRing(double w, double h, Color teal, Color gold, Color peach, double bassEnergy)
    {
        var cx = w * 0.5;
        var cy = h * 0.5;
        var baseR = Math.Min(InnerRadius, Math.Min(w, h) * 0.40) + bassEnergy * 4.0;
        var maxRay = Math.Max(18.0, Math.Min(w, h) * 0.5 - baseR - 6.0);

        var ring = new Ellipse
        {
            Width = baseR * 2,
            Height = baseR * 2,
            Stroke = new SolidColorBrush(Color.FromArgb((byte)(75 + bassEnergy * 95), gold.R, gold.G, gold.B)),
            StrokeThickness = 1.6
        };
        Canvas.SetLeft(ring, cx - baseR);
        Canvas.SetTop(ring, cy - baseR);
        _canvas.Children.Add(ring);

        for (var i = 0; i < RadialCount; i++)
        {
            var angle = (i / (double)RadialCount) * Math.PI * 2.0 - Math.PI * 0.5;
            var cos = Math.Cos(angle);
            var sin = Math.Sin(angle);

            var v = _smooth[i];
            var len = 4.0 + v * maxRay;
            var pLen = 7.0 + _peaks[i] * maxRay;
            var t = Math.Abs(Math.Sin(angle));
            var c = t < 0.5 ? LerpColor(teal, gold, t * 2.0) : LerpColor(gold, peach, (t - 0.5) * 2.0);

            _canvas.Children.Add(new Line
            {
                X1 = cx + cos * (baseR + 2),
                Y1 = cy + sin * (baseR + 2),
                X2 = cx + cos * (baseR + 2 + len),
                Y2 = cy + sin * (baseR + 2 + len),
                Stroke = new SolidColorBrush(Color.FromArgb((byte)(145 + v * 110), c.R, c.G, c.B)),
                StrokeThickness = 3.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });

            var dot = new Ellipse
            {
                Width = 3.4,
                Height = 3.4,
                Fill = new SolidColorBrush(Color.FromArgb(215, peach.R, peach.G, peach.B))
            };
            Canvas.SetLeft(dot, cx + cos * (baseR + 5 + pLen) - 1.7);
            Canvas.SetTop(dot, cy + sin * (baseR + 5 + pLen) - 1.7);
            _canvas.Children.Add(dot);
        }
    }

    private static Color LerpColor(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            255,
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }
}
