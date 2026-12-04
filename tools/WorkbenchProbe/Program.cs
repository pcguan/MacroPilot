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
        var window = new MainWindow(new MacroDocument(), new ObservableCollection<MacroPlan> { plan });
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
        Layout(1320, 800);
        Check(Element<Border>("InspectorPanel").Visibility == Visibility.Visible, "Wide inspector");
        // This probe lays out an off-screen visual. Caption glyphs normally set their brushes on Loaded.
        foreach (var caption in Descendants<Wpf.Ui.Controls.TitleBarButton>(body))
            caption.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        var run = Element<Button>("RunButton");
        var glyph = Descendants<System.Windows.Shapes.Path>(run).Single(path => ReferenceEquals(path.Data, run.Content));
        Check(((SolidColorBrush)glyph.Stroke).Color == ((SolidColorBrush)run.Foreground).Color, "Rendered run glyph contrast");

        if (args.Length >= 1)
        {
            Element<Grid>("PagePlans").BeginAnimation(UIElement.OpacityProperty, null);
            var bitmap = new RenderTargetBitmap(1320, 800, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(body);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(args[0]);
            encoder.Save(stream);
        }
        Click("LibraryCloseButton");
        Check(Element<Button>("LibraryOpenButton").Visibility == Visibility.Visible, "Library reopen affordance");
        Click("LibraryOpenButton");
        Check(Element<Border>("PlanLibrary").Visibility == Visibility.Visible, "Library restored");
        Layout(900, 600);
        Check(Element<Border>("InspectorPanel").Visibility == Visibility.Collapsed, "Compact inspector");
        Check(Element<Button>("InspectorOpenButton").Visibility == Visibility.Visible, "Inspector reopen affordance");
        Click("InspectorOpenButton");
        Check(Element<Border>("InspectorPanel").Visibility == Visibility.Visible, "Compact inspector opens");
        // Use a clean plan so that navigating also exercises the normal dirty-state guard.
        Element<ListBox>("StepsList").SelectedIndex = 0;
        Click("UndoButton");
        Click("NavAssets");
        Check(Element<Border>("PageAssets").Visibility == Visibility.Visible, "Open asset library");
        Console.WriteLine("WorkbenchProbe passed: compiled shell, selection, inline edit, wait, undo, paths, two sizes, assets.");
    }
}
