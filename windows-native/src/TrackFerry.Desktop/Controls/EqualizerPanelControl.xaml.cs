using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TrackFerry.CoreBridge.Audio;
using TrackFerry.Desktop.Services;
using Windows.Foundation;
using Windows.UI;

namespace TrackFerry.Desktop.Controls;

public sealed partial class EqualizerPanelControl : UserControl
{
    private readonly AppServices _services = AppServices.Instance;
    private readonly float[] _gains = new float[EqPresets.BandCount];
    private readonly Slider[] _sliders = new Slider[EqPresets.BandCount];
    private readonly TextBlock[] _gainLabels = new TextBlock[EqPresets.BandCount];
    private readonly TextBlock[] _bandNameLabels = new TextBlock[EqPresets.BandCount];
    private string _activePresetId = "flat";
    private string _activePresetName = "原声";
    private float _activeWidth = 1.0f;
    private bool _isSyncing;
    private bool _isInitialized;

    public bool IsOpen => Visibility == Visibility.Visible;
    public event EventHandler<string>? EqChanged;

    public EqualizerPanelControl()
    {
        InitializeComponent();
        var shadow = new ThemeShadow();
        PanelCard.Shadow = shadow;
        PanelCard.Translation = new Vector3(0, 0, 56);

        BuildFaders();
        SyncFromSharedState();
        _services.EqualizerChanged += (_, _) => DispatcherQueue.TryEnqueue(SyncFromSharedState);
        EqCurveCanvas.SizeChanged += (_, _) => DrawFrequencyCurve();
        _isInitialized = true;
    }

    private void SyncFromSharedState()
    {
        _isSyncing = true;
        EqEnableSwitch.IsOn = _services.EqEnabled;
        _activePresetId = _services.EqPresetId;
        var matched = EqPresets.BuiltIn.FirstOrDefault(x => x.Id == _activePresetId);
        _activePresetName = matched?.Name ?? "自定义";
        _activeWidth = _services.EqStereoWidth;
        for (var i = 0; i < EqPresets.BandCount; i++)
        {
            _gains[i] = _services.EqGains[i];
            if (_sliders[i] is not null) _sliders[i].Value = _gains[i];
            if (_gainLabels[i] is not null) _gainLabels[i].Text = _gains[i] > 0 ? $"+{_gains[i]:0.0}" : $"{_gains[i]:0.0}";
        }
        _isSyncing = false;
        BuildPresetChips();
        UpdateEqSubtitle();
        DrawFrequencyCurve();
    }

    private void UpdateEqSubtitle()
    {
        if (EqSubtitleText is null || EqEnableSwitch is null) return;
        var enabled = EqEnableSwitch.IsOn;
        var widthNote = _activeWidth > 1.01f ? $" · 声场展宽 {_activeWidth:0.0}x" : string.Empty;
        EqSubtitleText.Text = enabled
            ? $"5 段实时参量均衡（60–14k Hz，与网页/电视对齐）· 当前：{_activePresetName}{widthNote}"
            : "均衡器已旁路（原声直通输出）";
    }

    public void Open()
    {
        Visibility = Visibility.Visible;
        BuildPresetChips();
        DrawFrequencyCurve();
    }

    public void Close() => Visibility = Visibility.Collapsed;

    public void RefreshTheme()
    {
        var p = _services.ThemeManager.CurrentPalette;
        for (var i = 0; i < EqPresets.BandCount; i++)
        {
            if (_gainLabels[i] is not null) _gainLabels[i].Foreground = new SolidColorBrush(p.Stone);
            if (_bandNameLabels[i] is not null) _bandNameLabels[i].Foreground = new SolidColorBrush(p.Ink3);
        }
        BuildPresetChips();
        DrawFrequencyCurve();
    }

    private void BuildFaders()
    {
        var p = _services.ThemeManager.CurrentPalette;
        FadersGrid.ColumnDefinitions.Clear();
        FadersGrid.Children.Clear();

        for (var i = 0; i < EqPresets.BandCount; i++)
        {
            var idx = i;
            FadersGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var col = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 6
            };

            var valTb = new TextBlock
            {
                Text = "0.0",
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(p.Stone)
            };
            _gainLabels[idx] = valTb;
            col.Children.Add(valTb);

            var slider = new Slider
            {
                Orientation = Orientation.Vertical,
                Height = 136,
                Minimum = EqPresets.MinGainDb,
                Maximum = EqPresets.MaxGainDb,
                StepFrequency = 0.5,
                Value = 0,
                HorizontalAlignment = HorizontalAlignment.Center,
                IsThumbToolTipEnabled = false
            };
            slider.Resources["SliderTrackValueFill"] = new SolidColorBrush(Color.FromArgb(255, 47, 127, 138));
            slider.Resources["SliderTrackValueFillPointerOver"] = new SolidColorBrush(Color.FromArgb(255, 47, 127, 138));
            slider.Resources["SliderTrackValueFillPressed"] = new SolidColorBrush(Color.FromArgb(255, 47, 127, 138));
            slider.Resources["SliderThumbBackground"] = new SolidColorBrush(Color.FromArgb(255, 47, 127, 138));
            slider.Resources["SliderThumbBackgroundPointerOver"] = new SolidColorBrush(Color.FromArgb(255, 224, 140, 104));
            slider.Resources["SliderThumbBackgroundPressed"] = new SolidColorBrush(Color.FromArgb(255, 224, 140, 104));

            slider.ValueChanged += (_, e) =>
            {
                if (_isSyncing) return;
                _gains[idx] = (float)e.NewValue;
                _gainLabels[idx].Text = e.NewValue > 0 ? $"+{e.NewValue:0.0}" : $"{e.NewValue:0.0}";
                _activePresetId = "custom";
                _activePresetName = "自定义";
                _activeWidth = 1.0f;
                BuildPresetChips();
                ApplyAudioEq();
                DrawFrequencyCurve();
            };
            _sliders[idx] = slider;
            col.Children.Add(slider);

            var bandTb = new TextBlock
            {
                Text = EqPresets.FrequencyLabels[idx],
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(p.Ink3)
            };
            _bandNameLabels[idx] = bandTb;
            col.Children.Add(bandTb);

            Grid.SetColumn(col, idx);
            FadersGrid.Children.Add(col);
        }
    }

    private void BuildPresetChips()
    {
        var p = _services.ThemeManager.CurrentPalette;
        PresetsWrapRow1.Children.Clear();
        PresetsWrapRow2.Children.Clear();

        for (var i = 0; i < EqPresets.BuiltIn.Count; i++)
        {
            var spec = EqPresets.BuiltIn[i];
            var active = _activePresetId == spec.Id;
            var btn = new Button
            {
                Content = spec.Name,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(13, 5, 13, 5),
                FontSize = 12,
                Background = active
                    ? new SolidColorBrush(Color.FromArgb(44, p.Stone.R, p.Stone.G, p.Stone.B))
                    : new SolidColorBrush(Colors.Transparent),
                Foreground = new SolidColorBrush(active ? p.Stone : p.Ink2),
                BorderBrush = new SolidColorBrush(active ? p.Stone : p.Line),
                BorderThickness = new Thickness(1)
            };
            btn.Click += (_, _) => ApplyPreset(spec);

            if (i < 4) PresetsWrapRow1.Children.Add(btn);
            else PresetsWrapRow2.Children.Add(btn);
        }
    }

    private void ApplyPreset(EqPreset spec)
    {
        _isSyncing = true;
        _activePresetId = spec.Id;
        _activePresetName = spec.Name;
        _activeWidth = spec.StereoWidth;
        for (var i = 0; i < EqPresets.BandCount; i++)
        {
            _gains[i] = spec.GainsDb[i];
            _sliders[i].Value = _gains[i];
            _gainLabels[i].Text = _gains[i] > 0 ? $"+{_gains[i]:0.0}" : $"{_gains[i]:0.0}";
        }
        _isSyncing = false;

        BuildPresetChips();
        ApplyAudioEq();
        DrawFrequencyCurve();
    }

    private void ApplyAudioEq()
    {
        if (!_isInitialized || EqEnableSwitch is null || EqSubtitleText is null) return;
        var enabled = EqEnableSwitch.IsOn;
        _services.UpdateEqualizer(enabled, _activePresetId, _gains, _activeWidth);
        UpdateEqSubtitle();
        EqChanged?.Invoke(this, enabled ? _activePresetName : "直通");
    }

    private void DrawFrequencyCurve()
    {
        if (!_isInitialized || EqCurveCanvas is null || EqEnableSwitch is null) return;
        var w = EqCurveCanvas.ActualWidth;
        var h = EqCurveCanvas.ActualHeight;
        if (w < 40 || h < 40) return;

        var p = _services.ThemeManager.CurrentPalette;
        EqCurveCanvas.Children.Clear();

        var padLeft = 42.0;
        var padRight = 14.0;
        var plotW = w - padLeft - padRight;
        var midY = h * 0.5;
        var count = EqPresets.BandCount;

        foreach (var ratio in new[] { 0.25, 0.5, 0.75 })
        {
            var y = h * ratio;
            EqCurveCanvas.Children.Add(new Line
            {
                X1 = padLeft,
                Y1 = y,
                X2 = w - padRight,
                Y2 = y,
                Stroke = new SolidColorBrush(ratio == 0.5 ? p.Line : Color.FromArgb(45, p.Ink3.R, p.Ink3.G, p.Ink3.B)),
                StrokeThickness = ratio == 0.5 ? 1.2 : 0.8
            });
        }

        var pts = new Point[count];
        for (var i = 0; i < count; i++)
        {
            var x = padLeft + i / (double)(count - 1) * plotW;
            var g = EqEnableSwitch.IsOn ? _gains[i] : 0f;
            var y = midY - (g / 12.0) * (h * 0.42);
            pts[i] = new Point(x, y);

            EqCurveCanvas.Children.Add(new Line
            {
                X1 = x,
                Y1 = 4,
                X2 = x,
                Y2 = h - 4,
                Stroke = new SolidColorBrush(Color.FromArgb(26, p.Ink3.R, p.Ink3.G, p.Ink3.B)),
                StrokeThickness = 0.8
            });
        }

        var teal = p.IsDark ? Color.FromArgb(255, 88, 198, 208) : Color.FromArgb(255, 47, 127, 138);
        var peach = p.IsDark ? Color.FromArgb(255, 255, 186, 152) : Color.FromArgb(255, 224, 140, 104);

        var strokeFig = new PathFigure { StartPoint = pts[0], IsClosed = false };
        var fillFig = new PathFigure { StartPoint = new Point(pts[0].X, midY), IsClosed = true };
        fillFig.Segments.Add(new LineSegment { Point = pts[0] });

        for (var i = 0; i < count - 1; i++)
        {
            var p0 = i > 0 ? pts[i - 1] : pts[i];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = i + 2 < count ? pts[i + 2] : p2;

            var cp1 = new Point(p1.X + (p2.X - p0.X) / 6.0, p1.Y + (p2.Y - p0.Y) / 6.0);
            var cp2 = new Point(p2.X - (p3.X - p1.X) / 6.0, p2.Y - (p3.Y - p1.Y) / 6.0);
            strokeFig.Segments.Add(new BezierSegment { Point1 = cp1, Point2 = cp2, Point3 = p2 });
            fillFig.Segments.Add(new BezierSegment { Point1 = cp1, Point2 = cp2, Point3 = p2 });
        }
        fillFig.Segments.Add(new LineSegment { Point = new Point(pts[count - 1].X, midY) });

        var fillGeom = new PathGeometry();
        fillGeom.Figures.Add(fillFig);
        var fillGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        fillGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(72, teal.R, teal.G, teal.B), Offset = 0.0 });
        fillGrad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(72, peach.R, peach.G, peach.B), Offset = 1.0 });
        EqCurveCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = fillGeom, Fill = fillGrad });

        var strokeGeom = new PathGeometry();
        strokeGeom.Figures.Add(strokeFig);
        var strokeGrad = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
        strokeGrad.GradientStops.Add(new GradientStop { Color = teal, Offset = 0.0 });
        strokeGrad.GradientStops.Add(new GradientStop { Color = peach, Offset = 1.0 });
        EqCurveCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = strokeGeom,
            Stroke = strokeGrad,
            StrokeThickness = 2.6,
            StrokeLineJoin = PenLineJoin.Round
        });

        for (var i = 0; i < count; i++)
        {
            var pt = pts[i];
            var outer = new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = new SolidColorBrush(Color.FromArgb(70, peach.R, peach.G, peach.B))
            };
            Canvas.SetLeft(outer, pt.X - 5);
            Canvas.SetTop(outer, pt.Y - 5);
            EqCurveCanvas.Children.Add(outer);

            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = new SolidColorBrush(EqEnableSwitch.IsOn ? peach : p.Ink3)
            };
            Canvas.SetLeft(dot, pt.X - 3);
            Canvas.SetTop(dot, pt.Y - 3);
            EqCurveCanvas.Children.Add(dot);
        }
    }

    private void OnEqEnableToggled(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized) return;
        ApplyAudioEq();
        DrawFrequencyCurve();
    }

    private void OnResetFlatClick(object sender, RoutedEventArgs e) => ApplyPreset(EqPresets.BuiltIn[0]);
    private void OnBackdropTapped(object sender, TappedRoutedEventArgs e) => Close();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
