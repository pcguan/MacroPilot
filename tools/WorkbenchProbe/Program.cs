// Exercises the compiled WPF editor and its actual event handlers without starting a desktop session.
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.IO;
using MacroPilot;
using MacroPilot.Models;

internal static class Program
{
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        var theme = args.Length > 1 ? args[1] : "Light";
        MacroPilot.Services.ThemeManager.Apply(theme);
        var wait = new MacroStep { Type = "Wait", DurationMs = 3000 };
        var mouse = new MacroStep { Type = "MouseClickAt", MoveMonitor = "DISPLAY1", MoveNormX = 0.4, MoveNormY = 0.5 };
        var group = new MacroStep { Type = "Group", Children = new() { mouse }, PreRunAction = new MacroStep { Type = "KeyTap", Key = "F" } };
        var plan = new MacroPlan { Name = "每日工作流", Steps = new() { wait, group } };
        var window = new MainWindow(new MacroDocument(), new ObservableCollection<MacroPlan> { plan },
            Path.Combine(Path.GetTempPath(), "MacroPilot-probe-" + Guid.NewGuid().ToString("N")));
        T Element<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        void Click(string name) => Element<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); }
        Click("NavPlans");
        Element<ListBox>("PlansList").SelectedIndex = 0;
        Element<ListBox>("StepsList").SelectedIndex = 0;
        Check(Element<StackPanel>("InspectorForm").DataContext == wait, "Inspector selection");
        Element<TextBox>("QuickNote").Text = "等待界面完成加载";
        Check(wait.Note == "等待界面完成加载" && plan.Dirty, "Inline edit and dirty state");
        Element<TextBox>("QuickWait").Text = "2500";
        Click("ApplyWaitButton");
        Check(wait.DurationMs == 2500, "Apply wait");
        Click("UndoButton");
        Check(plan.Steps[0].DurationMs == 3000, "Undo wait");
        var rows = new List<MacroStep>();
        MainWindow.BuildRunRows(group.Clone(), "2", rows);
        Check(rows.Count == 3 && rows[1].RunPath == "2.1" && rows[2].RunPath.StartsWith("2 / "), "Nested and listener paths");
        Check(!System.Text.Json.JsonSerializer.Serialize(rows[1]).Contains("RunPath"), "Transient path");
        var body = (FrameworkElement)window.Content;
        Element<ListBox>("StepsList").SelectedIndex = 0;
        void Layout(int width, int height)
        {
            body.Measure(new Size(width, height));
            body.Arrange(new Rect(0, 0, width, height));
            body.UpdateLayout();
        }
        group = plan.Steps[1];
        group.IsExpanded = true;
        Layout(1320, 800);
        var layer = Element<Canvas>("InspectorLayer");
        var surface = Element<Border>("WorkflowSurface");
        Rect Bounds(FrameworkElement part) => part.TransformToAncestor(body).TransformBounds(new Rect(part.RenderSize));
        void CheckOverlay(int width, int height)
        {
            Layout(width, height);
            Check(layer.Visibility == Visibility.Collapsed, "Inspector starts closed");
            var before = Bounds(surface);
            Click("InspectorOpenButton");
            Layout(width, height);
            var overlay = Bounds(Element<Border>("InspectorPanel"));
            Check(layer.Visibility == Visibility.Visible && before == Bounds(surface), "Open preserves flow bounds");
            Check(overlay.Right == before.Right && overlay.Top == before.Top && overlay.Height == before.Height
                && overlay.Left > before.Left, "Panel overlays right side of flow");
            // Hit-testing, not just intersecting rectangles: the right edge belongs to the drawer.
            Check(VisualTreeHelper.HitTest(layer, new Point(layer.ActualWidth - 12, 25)) != null
                && VisualTreeHelper.HitTest(layer, new Point(3, 25)) == null
                && VisualTreeHelper.HitTest(surface, new Point(3, 25)) != null, "Uncovered workflow stays interactive");
            Element<ListBox>("StepsList").SelectedIndex = 1;
            Layout(width, height);
            Check(before == Bounds(surface) && Element<StackPanel>("InspectorForm").DataContext == group,
                "Selection updates inspector without reflow");
            Click("InspectorCloseButton");
            Layout(width, height);
            Check(layer.Visibility == Visibility.Collapsed && before == Bounds(surface), "Close preserves flow bounds");
            var list = Element<ListBox>("StepsList");
            foreach (var rowName in new[] { "HeaderBorder", "ChildBorder" })
            {
                var row = Descendants<Border>(list).First(border => border.Name == rowName);
                list.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice,
                    0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent, Source = row });
                Layout(width, height);
                Check(layer.Visibility == Visibility.Visible && Bounds(surface) == before &&
                    Element<StackPanel>("InspectorForm").DataContext == row.DataContext, "Click opens properties for " + rowName);
                Click("InspectorCloseButton");
            }
            list.SelectedIndex = 0;
        }
        CheckOverlay(1320, 800);
        // This probe lays out an off-screen visual. Caption glyphs normally set their brushes on Loaded.
        foreach (var caption in Descendants<Wpf.Ui.Controls.TitleBarButton>(body))
            caption.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var run = Element<Button>("RunButton");
        var glyph = Descendants<System.Windows.Shapes.Path>(run).Single(path => ReferenceEquals(path.Data, run.Content));
        Check(((SolidColorBrush)glyph.Stroke).Color == ((SolidColorBrush)run.Foreground).Color, "Rendered run glyph contrast");

        if (args.Length >= 1)
        {
            Element<Grid>("PagePlans").BeginAnimation(UIElement.OpacityProperty, null);
            void Capture(string file)
            {
                var bitmap = new RenderTargetBitmap(1320, 800, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(body);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(file);
                encoder.Save(stream);
            }
            Capture(Path.ChangeExtension(args[0], ".closed.png"));
            Click("InspectorOpenButton");
            Layout(1320, 800);
            Capture(args[0]);
            Click("InspectorCloseButton");
        }
        Click("LibraryCloseButton");
        Check(Element<Button>("LibraryOpenButton").Visibility == Visibility.Visible, "Library reopen affordance");
        Click("LibraryOpenButton");
        Check(Element<Border>("PlanLibrary").Visibility == Visibility.Visible, "Library restored");
        Layout(900, 600);
        CheckOverlay(900, 600);
        double flowWidth = Element<Border>("WorkflowSurface").ActualWidth;
        window.AppendRecording(plan, new[] { new MacroStep { Type = "MouseClickAt" }, new MacroStep { Type = "KeyTap", Key = "F" } });
        Layout(900, 600);
        Check(plan.Steps.Count == 4 && Element<Border>("WorkflowSurface").ActualWidth == flowWidth, "Append recording without shifting flow");
        Click("UndoButton");
        Check(plan.Steps.Count == 2 && plan.Steps[0].DurationMs == 3000, "Undo recording as one edit");
        Check(window.FindName("NavAssets") == null && window.FindName("NavCloud") != null, "Navigation destinations");
        Click("UndoButton"); // revert the original note before leaving the editor
        Click("NavCloud");
        var host = Element<ContentControl>("PageCloud");
        Check(host.Visibility == Visibility.Visible && host.Content is MacroPilot.Cloud.CloudPage, "Cloud embedded in main navigation");
        var firstCloudView = host.Content;
        Click("NavPlans");
        Click("NavCloud");
        Check(ReferenceEquals(host.Content, firstCloudView), "Cloud page state survives navigation");
        Console.WriteLine("WorkbenchProbe passed: compiled shell, selection, inline edit, wait, undo, paths, two sizes, append recording and undo.");
    }
}
