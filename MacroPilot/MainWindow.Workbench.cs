using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using MacroPilot.Models;
using MacroPilot.Services;

namespace MacroPilot;

public sealed class RowTextWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double width ? Math.Max(120, width - 185) : 240d;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow
{
    private GridLength _libraryWidth = new(214);
    private void LibraryToggle_Click(object sender, RoutedEventArgs e)
    {
        bool hide = PlanLibrary.Visibility == Visibility.Visible;
        if (hide) _libraryWidth = LibraryColumn.Width;
        LibraryColumn.MinWidth = hide ? 36 : 175;
        LibraryColumn.Width = hide ? new GridLength(36) : _libraryWidth;
        PlanLibrary.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        LibrarySplitter.Visibility = PlanLibrary.Visibility;
        LibraryOpenButton.Visibility = hide ? Visibility.Visible : Visibility.Collapsed;
        (hide ? LibraryOpenButton : LibraryCloseButton).Focus();
    }
    private bool _fillingInspector;
    private bool _noteSnapshotTaken;
    private void InspectorOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_focusedStep == null && StepsList.Items.Count > 0) StepsList.SelectedIndex = 0;
        InspectorLayer.Visibility = Visibility.Visible;
        InspectorCloseButton.Focus();
    }

    private void InspectorClose_Click(object sender, RoutedEventArgs e)
    {
        InspectorLayer.Visibility = Visibility.Collapsed;
        InspectorOpenButton.Focus();
    }

    private void StepsList_OpenInspectorOnClick(object sender, MouseButtonEventArgs e)
    {
        // Wait for release so the drawer cannot intercept the drag gesture or a context menu.
        if (IsBatchMode || e.OriginalSource is not DependencyObject source) return;
        for (var node = source; node != null && node != StepsList; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is System.Windows.Controls.Primitives.ButtonBase || node is TextBlock { Name: "GroupChevron" or "ChildChevron" }) return;
            if (node is Border { Name: "HeaderBorder" or "ChildBorder", DataContext: MacroStep step })
            {
                SetFocusedStep(step);
                InspectorLayer.Visibility = Visibility.Visible;
                return;
            }
            if (node is not System.Windows.Media.Visual) return;
        }
    }
    private void ShowInspectorStep(MacroStep? step)
    {
        _fillingInspector = true;
        try
        {
            InspectorForm.DataContext = step;
            InspectorForm.Visibility = step == null ? Visibility.Collapsed : Visibility.Visible;
            InspectorEmpty.Visibility = step == null ? Visibility.Visible : Visibility.Collapsed;
            QuickNote.Text = step?.Note ?? "";
            QuickWait.Text = step?.DurationMs.ToString() ?? "";
            bool coordinate = step?.Type is "MouseMove" or "MouseClickAt";
            PositionField.Visibility = coordinate ? Visibility.Visible : Visibility.Collapsed;
            if (coordinate && step != null)
            {
                bool legacy = string.IsNullOrEmpty(step.MoveMonitor);
                TargetMonitorLabel.Text = legacy ? "主显示器" : step.MoveMonitor;
                UpdateTargetMarker(step);
                CoordinateLabel.Text = legacy ? "主屏坐标（像素）" : step.MoveMonitor + " · 屏内位置（%）";
                QuickX.Text = legacy ? step.X.ToString() : (step.MoveNormX * 100).ToString("G12");
                QuickY.Text = legacy ? step.Y.ToString() : (step.MoveNormY * 100).ToString("G12");
            }
            WaitField.Visibility = step?.Type == "Wait" ? Visibility.Visible : Visibility.Collapsed;
            _noteSnapshotTaken = false;
        }
        finally { _fillingInspector = false; }
    }
    private MacroStep? InspectorTarget() => _plan == null || InspectorForm.DataContext is not MacroStep step
        ? null : PlanEditing.ResolveTarget(_plan.Steps, step, null);
    private void QuickNote_Focus(object sender, KeyboardFocusChangedEventArgs e) => _noteSnapshotTaken = false;
    private void QuickNote_Changed(object sender, TextChangedEventArgs e)
    {
        if (_fillingInspector || InspectorTarget() is not { } step || step.Note == QuickNote.Text) return;
        if (!_noteSnapshotTaken) PushUndo();
        _noteSnapshotTaken = true;
        step.Note = QuickNote.Text;
        step.NotifyWorkbenchEdit();
        // Compare/serialize the plan once on leaving the field, not on every keystroke.
        _plan!.Dirty = true;
        SaveButton.IsEnabled = true;
    }
    private void InspectorEnable_Click(object sender, RoutedEventArgs e)
    {
        if (InspectorTarget() is not { } step) return;
        PushUndo();
        step.Disabled = !step.Disabled;
        MarkDirty();
    }
    private void InspectorHumanize_Click(object sender, RoutedEventArgs e)
    {
        if (InspectorTarget() is not { } step) return;
        PushUndo();
        step.Humanize = !step.Humanize;
        step.NotifyWorkbenchEdit();
        MarkDirty();
    }
    private void UpdateTargetMarker(MacroStep step)
    {
        bool normalized = !string.IsNullOrEmpty(step.MoveMonitor)
            && double.IsFinite(step.MoveNormX) && double.IsFinite(step.MoveNormY);
        TargetMarker.Visibility = normalized ? Visibility.Visible : Visibility.Collapsed;
        if (!normalized) return;
        Canvas.SetLeft(TargetMarker, 132 * Math.Clamp(step.MoveNormX, 0, 1));
        Canvas.SetTop(TargetMarker, 54 * Math.Clamp(step.MoveNormY, 0, 1));
    }
    private void ApplyPosition_Click(object sender, RoutedEventArgs e)
    {
        if (InspectorTarget() is not { Type: "MouseMove" or "MouseClickAt" } step) return;
        if (string.IsNullOrEmpty(step.MoveMonitor))
        {
            if (!int.TryParse(QuickX.Text, out int x) || !int.TryParse(QuickY.Text, out int y))
            { ShowToast("请输入整数像素坐标"); return; }
            if (x == step.X && y == step.Y) return;
            PushUndo();
            step.X = x;
            step.Y = y;
        }
        else
        {
            if (!double.TryParse(QuickX.Text, out var x) || !double.TryParse(QuickY.Text, out var y)
                || !double.IsFinite(x) || !double.IsFinite(y) || x < 0 || x > 100 || y < 0 || y > 100)
            { ShowToast("屏内位置范围为 0–100%"); return; }
            if (QuickX.Text == (step.MoveNormX * 100).ToString("G12") && QuickY.Text == (step.MoveNormY * 100).ToString("G12")) return;
            PushUndo();
            step.MoveNormX = x / 100;
            step.MoveNormY = y / 100;
        }
        UpdateTargetMarker(step);
        step.NotifyWorkbenchEdit();
        MarkDirty();
    }
    private void ApplyWait_Click(object sender, RoutedEventArgs e)
    {
        if (InspectorTarget() is not { Type: "Wait" } step) return;
        if (!int.TryParse(QuickWait.Text, out var ms) || ms < 0)
        {
            ShowToast("请输入非负整数毫秒");
            QuickWait.Focus();
            return;
        }
        if (step.DurationMs == ms) return;
        PushUndo();
        step.DurationMs = ms;
        step.DurationUnit = 0;
        step.NotifyWorkbenchEdit();
        MarkDirty();
    }
    private void InspectorEdit_Click(object sender, RoutedEventArgs e)
    {
        if (InspectorTarget() is not { } step) return;
        if (FindParentGroup(step) != null) EditChild(step);
        else { StepsList.SelectedItem = step; EditSelected(); }
    }
    private void SearchPlan_Click(object sender, RoutedEventArgs e)
    {
        var dialog = MakeDialog("搜索方案");
        var query = new TextBox { Margin = new Thickness(0, 0, 0, 10) };
        var list = new ListBox { DisplayMemberPath = nameof(MacroPlan.Name), MinHeight = 140, MaxHeight = 360 };
        void Filter()
        {
            list.ItemsSource = _plans.Where(p => p.Name.Contains(query.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            list.SelectedIndex = list.Items.Count > 0 ? 0 : -1;
        }
        void Accept() { if (list.SelectedItem != null) dialog.DialogResult = true; }
        query.TextChanged += (_, _) => Filter();
        list.MouseDoubleClick += (_, _) => Accept();
        dialog.PreviewKeyDown += (_, key) =>
        {
            if (key.Key == Key.Enter) { key.Handled = true; Accept(); }
            else if (key.Key == Key.Escape) { key.Handled = true; dialog.DialogResult = false; }
            else if (key.Key == Key.Down && query.IsKeyboardFocused && list.Items.Count > 0) { list.Focus(); key.Handled = true; }
        };
        var body = new StackPanel { Margin = new Thickness(20) };
        body.Children.Add(query); body.Children.Add(list);
        dialog.Content = body;
        Filter();
        dialog.ContentRendered += (_, _) => query.Focus();
        if (dialog.ShowDialog() == true && list.SelectedItem is MacroPlan chosen)
        {
            PlansList.SelectedItem = chosen;
            if (PlansList.SelectedItem is MacroPlan actual) PlansList.ScrollIntoView(actual);
        }
    }

    private void RefreshScreenLayout()
    {
        var screens = Input.ScreenInfo.All();
        ScreenLayout.Children.Clear();
        ScreenLegend.Text = string.Join("   ·   ", screens.Select(screen => screen.Label));
        if (screens.Count == 0) return;
        var left = screens.Min(screen => screen.Left);
        var top = screens.Min(screen => screen.Top);
        double width = screens.Max(screen => screen.Right) - left;
        double height = screens.Max(screen => screen.Bottom) - top;
        double scale = Math.Min(560 / width, 108 / height);
        ScreenLayout.Width = width * scale;
        ScreenLayout.Height = height * scale;
        foreach (var screen in screens)
        {
            var tile = new Border
            {
                Width = Math.Max(1, screen.Width * scale - 2),
                Height = Math.Max(1, screen.Height * scale - 2),
                CornerRadius = new CornerRadius(4),
                ToolTip = screen.Device,
                Child = new TextBlock { Text = screen.Number.ToString(), VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center, FontSize = 18 }
            };
            tile.SetResourceReference(Border.BackgroundProperty, screen.Primary ? "Selected" : "ButtonBg");
            Canvas.SetLeft(tile, (screen.Left - left) * scale);
            Canvas.SetTop(tile, (screen.Top - top) * scale);
            ScreenLayout.Children.Add(tile);
        }
    }

    private void LogFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (LogList?.ItemsSource == null) return;
        var view = CollectionViewSource.GetDefaultView(LogList.ItemsSource);
        view.Filter = LogFilter.SelectedIndex == 1 ? entry => entry is LogEntry { Level: "Warning" or "Error" }
            or LogEntry { StatusKind: "Fail" or "Stopped" } : null;
        if (view is System.ComponentModel.ICollectionViewLiveShaping live && live.CanChangeLiveFiltering)
        {
            if (!live.LiveFilteringProperties.Contains(nameof(LogEntry.StatusKind)))
                live.LiveFilteringProperties.Add(nameof(LogEntry.StatusKind));
            live.IsLiveFiltering = LogFilter.SelectedIndex == 1;
        }
    }
    private void FollowLog_Click(object sender, RoutedEventArgs e)
    {
        if (FollowLog.IsChecked == true && LogList.Items.Count > 0)
            LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
    }
}
