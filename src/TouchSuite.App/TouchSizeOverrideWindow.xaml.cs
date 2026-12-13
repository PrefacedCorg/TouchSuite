using System.Windows;
using System.Windows.Controls;

namespace TouchSuite.App;

public partial class TouchSizeOverrideWindow : Window
{
    private bool _loading;

    public TouchSizeOverrideWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _loading = true;
        try
        {
            EnableOverrideCheck.IsChecked = TouchSizeOverride.Enabled;
            WidthBox.Text = TouchSizeOverride.WidthRaw.ToString();
            HeightBox.Text = TouchSizeOverride.HeightRaw.ToString();
        }
        finally
        {
            _loading = false;
        }
        Apply();
    }

    private void OnOverrideChanged(object sender, RoutedEventArgs e)
    {
        if (!_loading) Apply();
    }

    private void OnOverrideTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading) Apply();
    }

    private void Apply()
    {
        if (EnableOverrideCheck is null || WidthBox is null || HeightBox is null || StateText is null)
            return;

        bool enabled = EnableOverrideCheck.IsChecked == true;
        bool widthOk = int.TryParse(WidthBox.Text.Trim(), out int width);
        bool heightOk = int.TryParse(HeightBox.Text.Trim(), out int height);
        bool valid = widthOk && heightOk
            && width >= TouchSizeOverride.MinimumRaw && width <= TouchSizeOverride.MaximumRaw
            && height >= TouchSizeOverride.MinimumRaw && height <= TouchSizeOverride.MaximumRaw;

        TouchSizeOverride.Set(enabled && valid, width, height);

        if (!enabled)
        {
            StateText.Text = "未启用。";
            StateText.Foreground = System.Windows.Media.Brushes.DimGray;
        }
        else if (!valid)
        {
            StateText.Text = "输入无效：raw 宽高必须是 1 到 1000000 之间的整数。";
            StateText.Foreground = System.Windows.Media.Brushes.DarkOrange;
        }
        else
        {
            StateText.Text = $"已启用：原始 HID 触点按 W={width}、H={height} 计数计算。";
            StateText.Foreground = System.Windows.Media.Brushes.SeaGreen;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnClosed(object? sender, EventArgs e)
    {
        TouchSizeOverride.Disable();
    }
}
