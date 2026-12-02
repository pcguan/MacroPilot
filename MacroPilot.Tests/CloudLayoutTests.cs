using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Xunit;

namespace MacroPilot.Tests;

public sealed class CloudLayoutTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccountAndSyncControlsFitMinimumWindowWithoutNetworkOrProfileAccess(bool logged)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                _ = typeof(Wpf.Ui.Controls.FluentWindow).Assembly;
                XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
                XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
                string fixtures = Path.Combine(AppContext.BaseDirectory, "LayoutFixtures");
                var app = XDocument.Load(Path.Combine(fixtures, "App.xaml"));
                var window = XDocument.Load(Path.Combine(fixtures, "CloudWindow.xaml"));
                var root = new XElement(window.Root!.Element(p + "Grid")!);
                foreach (var node in root.DescendantsAndSelf())
                    foreach (var handler in new[] { "Click", "TextChanged", "SelectionChanged" }) node.Attribute(handler)?.Remove();
                root.SetAttributeValue("xmlns", p.NamespaceName);
                root.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);
                root.SetAttributeValue(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml");
                root.SetAttributeValue("Background", "{DynamicResource Bg}");
                root.AddFirst(new XElement(p + "Grid.Resources", new XElement(app.Descendants(p + "ResourceDictionary").First())));
                using var reader = root.CreateReader();
                var grid = (Grid)XamlReader.Load(reader);
                ((Grid)grid.FindName("LoginForm")).Visibility = logged ? Visibility.Collapsed : Visibility.Visible;
                ((Grid)grid.FindName("PasswordForm")).Visibility = logged ? Visibility.Visible : Visibility.Collapsed;
                ((TextBlock)grid.FindName("AccountLabel")).Text = logged ? "my_username_123" : "尚未登录";
                if (logged)
                {
                    ((Button)grid.FindName("LogoutButton")).Visibility = Visibility.Visible;
                    ((Button)grid.FindName("PasswordToggle")).Visibility = Visibility.Visible;
                }
                ((ListBox)grid.FindName("LocalPlans")).Items.Add(new MacroPilot.Models.MacroPlan { Name = "本地测试方案" });
                ((ListBox)grid.FindName("LocalPlans")).SelectedIndex = 0;
                ((ListBox)grid.FindName("RemotePlans")).Items.Add(new MacroPilot.Cloud.CloudPlanInfo(new string('a', 32), "云端测试方案", 2, "", 8704, 1796120000));
                ((TextBlock)grid.FindName("EmptyLabel")).Visibility = Visibility.Collapsed;
                ((TextBlock)grid.FindName("LocalCount")).Text = "1/1 已选";
                ((TextBlock)grid.FindName("RemoteCount")).Text = "0/1 已选";
                grid.Measure(new Size(860, 620)); grid.Arrange(new Rect(0, 0, 860, 620)); grid.UpdateLayout();
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame); grid.UpdateLayout();
                Assert.Contains("本地测试方案", VisualTexts(grid));
                Assert.DoesNotContain("MacroPilot.Models.MacroPlan", VisualTexts(grid));
                var localList = (ListBox)grid.FindName("LocalPlans");
                localList.Items.Add(new MacroPilot.Models.MacroPlan { Name = "第二个方案" }); localList.SelectAll();
                Assert.Equal(2, localList.SelectedItems.Count);
                foreach (string name in new[] { "LocalPlans", "RemotePlans", logged ? "NewPasswordBox" : "PasswordBox" })
                {
                    var element = (FrameworkElement)grid.FindName(name);
                    var rect = element.TransformToAncestor(grid).TransformBounds(new Rect(element.RenderSize));
                    Assert.True(element.ActualWidth >= 100, name);
                    Assert.InRange(rect.Right, 1, grid.ActualWidth + 1);
                    Assert.InRange(rect.Bottom, 1, grid.ActualHeight + 1);
                }
                string? output = Environment.GetEnvironmentVariable("MACROPILOT_CLOUD_LAYOUT_DIR");
                if (!string.IsNullOrEmpty(output))
                {
                    Directory.CreateDirectory(output);
                    var image = new RenderTargetBitmap(860, 620, 96, 96, PixelFormats.Pbgra32);
                    image.Render(grid);
                    var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
                    using var file = File.Create(Path.Combine(output, logged ? "cloud-signed-in.png" : "cloud-signed-out.png"));
                    png.Save(file);
                }
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(thread.Join(2000));
    }
    internal static System.Collections.Generic.IEnumerable<string> VisualTexts(DependencyObject root)
    {
        if (root is TextBlock text) yield return text.Text;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var value in VisualTexts(VisualTreeHelper.GetChild(root, i))) yield return value;
    }
}
