using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TouchSuite.App;
using TouchSuite.App.Eraser;

namespace TouchSuite.Ink;

/// <summary>合并设置：墨迹渲染/粗细/输入说明 + 手掌擦参数与校准入口（内嵌 App 的 EraserPreviewPage）。</summary>
public partial class SettingsWindow : Window
{
    private readonly EraserPreviewPage _page = new();
    private readonly MainWindow? _main;
    private bool _initializing = true;

    public SettingsWindow(MainWindow? main = null)
    {
        _main = main;
        InitializeComponent();
        Host.Content = _page;

        ChkDComp.IsChecked = InkSettings.DComp;
        ChkD3DRender.IsChecked = InkSettings.D3DRender;
        ChkMultiMouse.IsChecked = InkSettings.MultiMouse;
        ChkDwmSync.IsChecked = InkSettings.DwmSync;
        ChkCidZero.IsChecked = InkSettings.CidZeroAlgorithm;
        ChkOverflowMerge.IsChecked = InkSettings.OverflowMerge;
        ChkPredictTouch.IsChecked = InkSettings.PredictionTouch;
        ChkPredictMouse.IsChecked = InkSettings.PredictionMouse;
        ChkSmoothing.IsChecked = InkSettings.Smoothing;
        ChkTaper.IsChecked = InkSettings.Taper;
        CmbWidthMode.SelectedIndex = InkSettings.WidthMode;
        CmbMaxFps.SelectedIndex = FpsToIndex(InkSettings.MaxFps);
        SliderWidth.Value = InkSettings.Width;
        SliderWidthScale.Value = InkSettings.WidthScale;
        SliderPressure.Value = InkSettings.PressureInfluence;
        SliderEraserArea.Value = InkSettings.EraserAreaSize;
        UpdateWidthLabels();

        Loaded += (_, _) =>
        {
            ReloadCalibration();
            _initializing = false;
        };
    }

    private void OnToggle(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        InkSettings.DComp = ChkDComp.IsChecked == true;
        InkSettings.D3DRender = ChkD3DRender.IsChecked == true;
        InkSettings.MultiMouse = ChkMultiMouse.IsChecked == true;
        InkSettings.DwmSync = ChkDwmSync.IsChecked == true;
        InkSettings.Smoothing = ChkSmoothing.IsChecked == true;
        InkSettings.Taper = ChkTaper.IsChecked == true;
        InkSettings.Save();
        _main?.ApplyInkSettings();
    }

    private void OnInputAlgoChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        InkSettings.CidZeroAlgorithm = ChkCidZero.IsChecked == true;
        InkSettings.OverflowMerge = ChkOverflowMerge.IsChecked == true;
        InkSettings.Save();
        _main?.ApplyInkSettings();
    }

    private void OnPredictionChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        InkSettings.PredictionTouch = ChkPredictTouch.IsChecked == true;
        InkSettings.PredictionMouse = ChkPredictMouse.IsChecked == true;
        InkSettings.Save();
        _main?.ApplyInkSettings();
    }

    private void OnWidthModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        InkSettings.WidthMode = CmbWidthMode.SelectedIndex;
        InkSettings.Save();
        _main?.ApplyInkSettings();
    }

    private static readonly int[] FpsOptions = { 60, 90, 120, 240 };

    private static int FpsToIndex(int fps)
    {
        int best = 0;
        for (int i = 1; i < FpsOptions.Length; i++)
        {
            if (Math.Abs(FpsOptions[i] - fps) < Math.Abs(FpsOptions[best] - fps))
                best = i;
        }
        return best;
    }

    private void OnMaxFpsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        int index = Math.Clamp(CmbMaxFps.SelectedIndex, 0, FpsOptions.Length - 1);
        InkSettings.MaxFps = FpsOptions[index];
        InkSettings.Save();
        _main?.ApplyInkSettings();
    }

    private void OnWidthChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        InkSettings.Width = e.NewValue;
        InkSettings.Save();
        UpdateWidthLabels();
        _main?.ApplyInkSettings();
    }

    private void OnWidthScaleChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        InkSettings.WidthScale = e.NewValue;
        InkSettings.Save();
        UpdateWidthLabels();
        _main?.ApplyInkSettings();
    }

    private void OnPressureChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        InkSettings.PressureInfluence = e.NewValue;
        InkSettings.Save();
        UpdateWidthLabels();
        _main?.ApplyInkSettings();
    }

    private void OnEraserAreaChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        InkSettings.EraserAreaSize = e.NewValue;
        InkSettings.Save();
        UpdateWidthLabels();
        _main?.ApplyInkSettings();
    }

    private void UpdateWidthLabels()
    {
        if (TxtWidth is null) return;
        TxtWidth.Text = $"{InkSettings.Width:0.0} px";
        TxtWidthScale.Text = $"×{InkSettings.WidthScale:0.0}";
        TxtPressure.Text = $"{InkSettings.PressureInfluence:0.00}";
        if (TxtEraserArea is not null)
            TxtEraserArea.Text = $"{InkSettings.EraserAreaSize:0} px";
    }

    private void ReloadCalibration()
    {
        try
        {
            string path = CalibrationResult.DefaultPath();
            if (!File.Exists(path))
            {
                CalibrationStatus.Text = "未校准（点“校准向导”）";
                return;
            }

            CalibrationResult? r = CalibrationResult.Load(path);
            if (r is null)
            {
                CalibrationStatus.Text = "校准文件无法读取";
                return;
            }

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            _page.Setup(dpi.DpiScaleX, dpi.DpiScaleY,
                r.PalmWidthPx, r.PalmHeightPx,
                r.PalmContactAreaPx2 ?? 0, r.FingerContactAreaPx2 ?? 0,
                r.PalmPressure, r.FingerPressure,
                r.ResX, r.ResY);
            _page.ApplySettings(r);
            CalibrationStatus.Text = $"已载入手掌 {r.PalmWidthPx:0}×{r.PalmHeightPx:0}px";
        }
        catch (Exception ex)
        {
            CalibrationStatus.Text = "载入失败：" + ex.Message;
        }
    }

    private void OnCalibrate(object sender, RoutedEventArgs e)
    {
        try
        {
            var wizard = new TouchSuite.App.MainWindow { Owner = this };
            wizard.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "校准向导打开失败：" + ex, "手掌擦", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        ReloadCalibration();
    }

    private void OnReload(object sender, RoutedEventArgs e) => ReloadCalibration();

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
