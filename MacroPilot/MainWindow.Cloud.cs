using System.Collections.Generic;
using System.Windows;
using MacroPilot.Cloud;
using MacroPilot.Models;

namespace MacroPilot;

public partial class MainWindow
{
    private CloudPage? _cloudPage;
    private void Cloud_Click(object sender, RoutedEventArgs e)
    {
        if (PageCloud.Visibility == Visibility.Visible) return;
        if (PagePlans.Visibility == Visibility.Visible && !EnsureCurrentPlanClean()) return;
        _cloudPage ??= new CloudPage(_plans, _plan, ImportCloudCopies, _cloudProfileDirectory);
        PageCloud.Content = _cloudPage;
        SetNav(NavCloud, PageCloud);
    }

    private void ImportCloudCopies(List<MacroPlan> copies)
    {
        if (PageCloud.Visibility == Visibility.Visible && _activity.IsIdle)
            AddPlansUnsaved(copies);
        else
        {
            // A transfer can finish after navigation. Preserve the foreground editor and its undo stack.
            foreach (var plan in copies)
            {
                plan.LocalScheduleId = "";
                plan.SavedSnapshot = null;
                plan.Dirty = true;
                _plans.Add(plan);
            }
            RefreshSaveState();
        }
        ShowToast($"已添加 {copies.Count} 个本地副本，可在方案页保存");
    }
}
