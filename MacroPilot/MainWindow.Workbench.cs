using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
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
    private bool? _showInspector;
    private bool _fillingInspector;
    private bool _noteSnapshotTaken;
    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e) => ArrangeInspector();
    private void InspectorToggle_Click(object sender, RoutedEventArgs e)
    {
        _showInspector = true;
        ArrangeInspector();
        InspectorCloseButton.Focus();
    }
    private void InspectorClose_Click(object sender, RoutedEventArgs e)
    {
        _showInspector = false;
        ArrangeInspector();
        InspectorOpenButton.Focus();
    }
    private void ArrangeInspector()
    {
        if (InspectorColumn == null || InspectorPanel == null) return;
        bool wide = PagePlans.ActualWidth >= 1000;
        bool show = _showInspector ?? wide;
        InspectorColumn.Width = new GridLength(wide && show ? 260 : 0);
        Grid.SetColumn(InspectorPanel, wide ? 3 : 2);
        InspectorPanel.HorizontalAlignment = wide ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        InspectorPanel.Width = wide ? double.NaN : 260;
        InspectorPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InspectorOpenButton.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        Panel.SetZIndex(InspectorPanel, 2);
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

    private sealed record AssetReference(string Label, string Image, string? TraceFile = null);
    private void RefreshAssets()
    {
        var assets = new List<AssetReference>();
        void Add(string label, string image)
        {
            if (!string.IsNullOrEmpty(image)) assets.Add(new(label, image));
        }
        void Conditions(string label, IRunCondition source)
        {
            Add(label, source.RunConditionImage);
            foreach (var condition in source.RunConditions) Add(label, condition.Image);
        }
        foreach (var plan in _plans)
        {
            Conditions(plan.Name + " / 方案条件", plan);
            foreach (var step in MacroStep.Flatten(plan.Steps))
            {
                var label = plan.Name + " / " + (string.IsNullOrWhiteSpace(step.Note) ? step.CategoryLabel : step.Note);
                Add(label, step.ClickImage);
                Conditions(label + " / 运行条件", step);
                foreach (var condition in step.UntilConditions) Add(label + " / 结束条件", condition.Image);
            }
        }
        var imageCount = assets.Count;
        bool unreadable = false;
        try
        {
            if (Directory.Exists(Storage.TraceDir))
                foreach (string file in Directory.EnumerateFiles(Storage.TraceDir, "mousetrace-*.csv").OrderByDescending(Path.GetFileName))
                    assets.Add(new AssetReference("轨迹 / " + Path.GetFileNameWithoutExtension(file), "", file));
        }
        catch (IOException) { unreadable = true; }
        catch (UnauthorizedAccessException) { unreadable = true; }
        AssetList.ItemsSource = assets;
        AssetSummary.Text = $"方案图片引用 {imageCount} 处  ·  已录制轨迹 {assets.Count - imageCount} 份" + (unreadable ? "  ·  轨迹目录不可读取" : "");
        AssetList.SelectedIndex = assets.Count > 0 ? 0 : -1;
    }
    private void AssetSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        AssetPreview.Source = null;
        TracePreview.Visibility = Visibility.Collapsed;
        AssetDescription.Text = "";
        if (AssetList.SelectedItem is not AssetReference asset) return;
        AssetDescription.Text = asset.Label;
        try
        {
            if (asset.TraceFile != null)
            {
                PreviewTrace(asset.TraceFile);
                return;
            }
            if (ImageStore.Bytes(asset.Image) is not { } bytes) { AssetDescription.Text += " · 图片不可用"; return; }
            using var stream = new MemoryStream(bytes, false);
            var preview = new BitmapImage();
            preview.BeginInit();
            preview.CacheOption = BitmapCacheOption.OnLoad;
            preview.DecodePixelWidth = 720;
            preview.StreamSource = stream;
            preview.EndInit();
            preview.Freeze();
            AssetPreview.Source = preview;
        }
        catch (Exception) { AssetDescription.Text += " · 素材无法预览"; }
    }
    private void PreviewTrace(string path)
    {
        // Only read the beginning of a possibly hours-long recording. The recorder may still own the file.
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        var points = new List<Point>();
        const int maxSamples = 512;
        for (var lineNumber = 0; lineNumber < maxSamples + 3 && reader.ReadLine() is { } line; lineNumber++)
        {
            var parts = line.Split(',');
            if (parts.Length >= 4 && int.TryParse(parts[^3], out int x) && int.TryParse(parts[^2], out int y))
                points.Add(new Point(x, y));
        }
        if (points.Count == 0) { AssetDescription.Text += " · 暂无采样"; return; }
        double left = points.Min(p => p.X), top = points.Min(p => p.Y);
        double scale = Math.Min(500 / Math.Max(1, points.Max(p => p.X) - left),
                                310 / Math.Max(1, points.Max(p => p.Y) - top));
        TraceLine.Points = new System.Windows.Media.PointCollection(
            points.Select(p => new Point(10 + (p.X - left) * scale, 10 + (p.Y - top) * scale)));
        TracePreview.Visibility = Visibility.Visible;
        AssetDescription.Text += $" · 起始 {points.Count} 个采样点";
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
