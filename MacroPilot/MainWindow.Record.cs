using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MacroPilot.Input;
using MacroPilot.Models;
using MacroPilot.Services;
using Button = System.Windows.Controls.Button;

namespace MacroPilot;

/// <summary>
/// 宏录制：点「录制」→ 主窗口最小化、屏幕顶部出一个固定悬浮条 → 用户在目标程序里做一遍操作 →
/// 点「完成」→ 事件流经 RecordingCompiler 归纳成动作列表 → 追加到录制开始时的方案。
/// 开始/结束都是手动点按钮（不占热键）；悬浮条固定不可拖动——采集层靠它的矩形排除"点完成这一下"。
/// </summary>
public partial class MainWindow
{
    private readonly InputRecorder _inputRec = new();
    private MacroPlan? _recordTarget;
    private Window? _recBar;
    private DispatcherTimer? _recBarTimer;
    private bool _restoreAfterRec;   // 录制前主窗口是否可见（从托盘状态开录就不还原）

    private void RecordPlan_Click(object sender, RoutedEventArgs e)
    {
        if (!RequireIdle("录制")) return;
        if (_plan == null) return;

        if (!_activity.TryBegin(ActivityKind.Recording)) return;
        _recordTarget = _plan;
        PagePlans.IsEnabled = false;
        try
        {
        // 悬浮条：固定在主屏顶部居中，不可拖动（采集层按它的矩形排除自身，位置必须整场稳定）
        var count = new TextBlock { Foreground = Brushes.White, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 14, 0), Text = "已录 0 个动作" };
        var dot = new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var title = new TextBlock { Text = "录制中", Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var okBtn = new Button { Content = "完成", Style = (Style)FindResource("PrimaryButton"), Height = 28, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 6, 0) };
        var cancelBtn = new Button { Content = "取消", Style = (Style)FindResource("GhostButton"), Height = 28, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(dot); row.Children.Add(title); row.Children.Add(count); row.Children.Add(okBtn); row.Children.Add(cancelBtn);

        var bar = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Topmost = true, SizeToContent = SizeToContent.WidthAndHeight,
            Background = Brushes.Transparent, WindowStartupLocation = WindowStartupLocation.Manual,
            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x24, 0x24, 0x26)),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 10, 8), Child = row,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.35, Color = Colors.Black },
            },
        };
        // 不抢焦点：录制的就是用户在目标程序里的操作，悬浮条抢了前台就把目标程序挤下去了
        bar.SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(bar).Handle;
            SetWindowLongPtr(h, -20, new IntPtr(GetWindowLongPtr(h, -20).ToInt64() | 0x08000000 /*NOACTIVATE*/ | 0x00000080 /*TOOLWINDOW*/));
        };
        bar.Loaded += (_, _) =>
        {
            // 摆到主屏顶部居中（DIP），再换算出物理像素矩形交给采集层做排除
            var wa = SystemParameters.WorkArea;
            bar.Left = wa.Left + (wa.Width - bar.ActualWidth) / 2;
            bar.Top = wa.Top + 10;
            bar.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closing || _recBar != bar || !bar.IsVisible) return;
                var dpi = VisualTreeHelper.GetDpi(bar);
                int l = (int)Math.Floor(bar.Left * dpi.DpiScaleX) - 4, t = (int)Math.Floor(bar.Top * dpi.DpiScaleY) - 4;
                int r = (int)Math.Ceiling((bar.Left + bar.ActualWidth) * dpi.DpiScaleX) + 4;
                int b = (int)Math.Ceiling((bar.Top + bar.ActualHeight) * dpi.DpiScaleY) + 4;
                if (!_inputRec.Start(new[] { (l, t, r, b) }, out var err))
                {
                    StopRecording();
                    RestoreAfterRecording();
                    ThemedDialog.Show(err, "无法开始录制", MessageBoxButton.OK, MessageBoxImage.Exclamation);
                }
            }), DispatcherPriority.Loaded);
        };
        okBtn.Click += (_, _) => FinishRecording(commit: true);
        cancelBtn.Click += (_, _) => FinishRecording(commit: false);

        bar.Closed += (_, _) =>
        {
            if (_recBar != bar) return;
            StopRecording();
            RestoreAfterRecording();
        };
        _recBar = bar;
        _restoreAfterRec = IsVisible;
        bar.Show();
        WindowState = WindowState.Minimized;   // 让开屏幕；MinimizeToTray 开着就顺势收进托盘，结束时按原状态还原

        _recBarTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _recBarTimer.Tick += (_, _) => count.Text = $"已录 {_inputRec.ActionCount} 个动作";
        _recBarTimer.Start();
        }
        catch
        {
            StopRecording(); RestoreAfterRecording();
            throw;
        }
    }

    private void FinishRecording(bool commit)
    {
        var target = _recordTarget;
        var events = StopRecording();
        if (_closing) return;
        RestoreAfterRecording();
        if (!commit) { ShowToast("已取消录制"); return; }

        var steps = RecordingCompiler.Compile(events, ScreenInfo.FromPoint);
        if (steps.Count == 0) { ShowToast("没有录到任何动作"); return; }

        if (target == null || !_plans.Contains(target)) { ShowToast("录制目标方案已移除"); return; }
        if (target != _plan && !EnsureCurrentPlanClean()) return;
        if (target != _plan) SelectPlanWithoutPrompt(target);
        AppendRecording(target, steps);
        SetNav(NavPlans, PagePlans);
        ShowToast($"已向「{target.Name}」追加 {steps.Count} 个动作");
    }

    internal void AppendRecording(MacroPlan target, System.Collections.Generic.IReadOnlyList<MacroStep> steps)
    {
        if (target != _plan || steps.Count == 0) return;
        PushUndo();
        foreach (var step in steps) target.Steps.Add(step);
        RefreshIndices();
        StepsList.SelectedItem = steps[^1];
        StepsList.ScrollIntoView(steps[^1]);
        MarkDirty();
    }

    private System.Collections.Generic.List<RecEvent> StopRecording()
    {
        _recordTarget = null;
        PagePlans.IsEnabled = true;
        _recBarTimer?.Stop(); _recBarTimer = null;
        var events = _inputRec.Stop();
        var bar = _recBar; _recBar = null;
        try { bar?.Close(); } catch { }
        _activity.Finish(ActivityKind.Recording);
        return events;
    }

    private void RestoreAfterRecording()
    {
        if (_closing || !_restoreAfterRec) return;
        _restoreAfterRec = false;
        ShowInTaskbar = true;
        Show();
        WindowState = WindowState.Normal;
        Services.WindowActivator.ActivateHwnd(new WindowInteropHelper(this).Handle);
    }
}
