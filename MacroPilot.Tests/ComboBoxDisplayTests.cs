using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using MacroPilot.Models;
using Xunit;

namespace MacroPilot.Tests;

public sealed class ComboBoxDisplayTests
{
    [Fact]
    public async Task SelectedObjectUsesDisplayMemberPathWithProductionTheme()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                _ = typeof(Wpf.Ui.Controls.FluentWindow).Assembly;
                XNamespace p = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
                XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
                var app = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "LayoutFixtures", "App.xaml"));
                var dictionary = app.Descendants(p + "ResourceDictionary").First();
                void Check(bool legacy)
                {
                    var resources = new XElement(dictionary);
                    if (legacy)
                        foreach (var presenter in resources.Descendants(p + "ContentPresenter").Where(e => (string?)e.Attribute("Content") == "{TemplateBinding SelectionBoxItem}"))
                            presenter.Attribute("ContentTemplateSelector")?.Remove();
                    var root = new XElement(p + "Grid", new XAttribute("xmlns", p.NamespaceName),
                        new XAttribute(XNamespace.Xmlns + "x", x.NamespaceName),
                        new XAttribute(XNamespace.Xmlns + "ui", "http://schemas.lepo.co/wpfui/2022/xaml"),
                        new XElement(p + "Grid.Resources", resources),
                        new XElement(p + "ComboBox", new XAttribute("Name", "Plans"), new XAttribute("DisplayMemberPath", "Name")));
                    using var reader = root.CreateReader(); var grid = (Grid)XamlReader.Load(reader);
                    var combo = (ComboBox)grid.FindName("Plans");
                    var plan = new MacroPlan { Name = "真实方案名称" };
                    combo.Items.Add(plan); combo.SelectedIndex = 0;
                    grid.Measure(new Size(400, 50)); grid.Arrange(new Rect(0, 0, 400, 50)); grid.UpdateLayout();
                    var frame = new DispatcherFrame();
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => frame.Continue = false));
                    Dispatcher.PushFrame(frame); grid.UpdateLayout();
                    var text = CloudLayoutTests.VisualTexts(combo).ToArray();
                    Assert.Contains(legacy ? "MacroPilot.Models.MacroPlan" : plan.Name, text);
                    if (!legacy) Assert.DoesNotContain("MacroPilot.Models.MacroPlan", text);
                }
                Check(true); Check(false);
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20)); Assert.True(thread.Join(2000));
    }
}
