using System.Collections.Generic;
using System.Windows;
using MacroPilot.Cloud;
using MacroPilot.Models;
using MacroPilot.Services;

namespace MacroPilot;

public partial class MainWindow
{
    private void Cloud_Click(object sender, RoutedEventArgs e)
    {
        if (_startingRun || _runner is { IsRunning: true })
        { ShowToast("请在方案停止后管理云端方案。"); return; }
        if (!EnsureCurrentPlanClean()) return;
        var window = new CloudWindow(new List<MacroPlan>(_plans), _plan) { Owner = this };
        window.ShowDialog();
        if (window.Downloaded.Count > 0)
        {
            // Same as file import: add a separate unsaved copy, with undo and explicit local save.
            AddPlansUnsaved(window.Downloaded);
            SetNav(NavPlans, PagePlans);
            ShowToast($"已导入 {window.Downloaded.Count} 个本地副本，请检查屏幕与目标窗口配置后保存。原方案未被覆盖。");
        }
    }
}
