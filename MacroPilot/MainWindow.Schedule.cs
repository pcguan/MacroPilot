using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MacroPilot.Models;
using MacroPilot.Services;

namespace MacroPilot;

public partial class MainWindow
{
    private DispatcherTimer? _scheduleTimer;
    private DateTime _lastScheduleCheck = DateTime.Now.AddMinutes(-1);
    private DateTime? _scheduledRunEnd;
    private readonly Dictionary<MacroPlan, PlanSchedule> _schedules = new();
    private sealed record ScheduledLaunch(MacroPlan Plan, PlanSchedule Rule, DateTime? End);
    private ScheduledLaunch? _pendingScheduled;
    internal static readonly string[] WeekCn = { "日", "一", "二", "三", "四", "五", "六" };
    internal static string DaysText(int days) => days is 0 or 127 ? "每天"
        : string.Join(" ", Enumerable.Range(0, 7).Where(i => (days & (1 << i)) != 0).Select(i => "周" + WeekCn[i]));

    private void StartScheduleTimer()
    {
        _scheduleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _scheduleTimer.Tick += (_, _) => CheckSchedule();
        _scheduleTimer.Start();
    }

    private PlanSchedule? ReadLegacySchedule()
    {
        var first = new DateTime(2000, 1, 1);
        if (_doc.ScheduleMode == "Daily" && _doc.ScheduleSecondOfDay is >= 0 and < 86400)
            return new(first.AddSeconds(_doc.ScheduleSecondOfDay), null, true,
                _doc.ScheduleDays == 0 ? 127 : _doc.ScheduleDays, _doc.ScheduleConflict == "Interrupt");
        if (_doc.ScheduleMode == "Once" && DateTime.TryParse(_doc.ScheduleOnceAt, out var at))
            return new(at, null, false, 0, _doc.ScheduleConflict == "Interrupt");
        return null;
    }

    private void RefreshScheduleMark()
    {
        _schedules.Clear();
        _doc.PlanSchedules ??= new();
        foreach (var plan in _plans)
        {
            if (!string.IsNullOrEmpty(plan.LocalScheduleId) && _doc.PlanSchedules.TryGetValue(plan.LocalScheduleId, out var rule) && rule is { IsValid: true })
                _schedules[plan] = rule;
            plan.IsScheduled = _schedules.ContainsKey(plan);
        }
        var legacy = _plans.FirstOrDefault(p => p.Name == _doc.ScheduledPlan);
        if (legacy != null && !_schedules.ContainsKey(legacy) && ReadLegacySchedule() is { IsValid: true } old)
        {
            old.LastStart = _doc.LegacyLastStart;
            legacy.IsScheduled = true;
            _schedules[legacy] = old;
        }
    }

    private void ClearScheduleIfPlan(string name)
    {
        if (_doc.ScheduledPlan != name) return;
        _doc.ScheduleMode = ""; _doc.ScheduledPlan = ""; _doc.LegacyLastStart = null;
        PersistSettings();
        RefreshScheduleMark();
    }

    private void RemoveScheduleFor(MacroPlan plan)
    {
        _schedules.Remove(plan);
        if (!string.IsNullOrEmpty(plan.LocalScheduleId) && _doc.PlanSchedules.Remove(plan.LocalScheduleId)) PersistSettings();
    }

    private void CheckSchedule()
    {
        var now = DateTime.Now;
        var previous = _lastScheduleCheck;
        _lastScheduleCheck = now;
        foreach (var (plan, rule) in _schedules)
        {
            if (rule.Due(previous, now) is not { } start) continue;
            var last = rule.LastStart;
            var legacy = _doc.ScheduleMode != "" && (string.IsNullOrEmpty(plan.LocalScheduleId) || !_doc.PlanSchedules.ContainsKey(plan.LocalScheduleId));
            rule.LastStart = start;
            if (legacy) _doc.LegacyLastStart = start;
            // Record consumption before launching: restarting the client cannot launch this occurrence twice.
            if (!Storage.SaveSettings(_doc))
            {
                rule.LastStart = last;
                if (legacy) _doc.LegacyLastStart = last;
                AddLog("Error", $"无法保存定时触发记录，已跳过「{plan.Name}」");
                continue;
            }
            var launch = new ScheduledLaunch(plan, rule, rule.EndFor(start));
            if (_activity.Kind == ActivityKind.Running &&
                (rule.Interrupt || _scheduledRunEnd <= now))
            {
                _pendingScheduled = launch;
                _runner?.Stop();
                continue;
            }
            LaunchScheduled(launch);
        }
    }

    private void LaunchScheduled(ScheduledLaunch launch)
    {
        if (!_plans.Contains(launch.Plan) || !_schedules.TryGetValue(launch.Plan, out var current)
            || current != launch.Rule || launch.End <= DateTime.Now) return;
        if (!_activity.IsIdle || launch.Plan.Steps.Count == 0)
        {
            AddLog("Warning", $"定时「{launch.Plan.Name}」已跳过：工作台正忙或方案为空。");
            return;
        }
        AddLog("Info", $"定时启动「{launch.Plan.Name}」");
        RunPlan(BuildRunPlan(launch.Plan), launch.Plan.Name, launch.End);
    }

    private void Schedule_Click(object sender, RoutedEventArgs e)
    {
        if (_plan is not { } target || !RequireIdle("设置定时")) return;
        _schedules.TryGetValue(target, out var existing);
        var now = DateTime.Now;
        var initial = existing?.Start ?? now.AddMinutes(1);
        var end = existing?.End ?? initial.AddHours(1);
        var win = MakeDialog("方案定时");
        var panel = new StackPanel();
        var mode = new ComboBox { ItemsSource = new[] { "关闭定时", "指定日期一次", "按星期重复" }, SelectedIndex = existing == null ? 0 : existing.Weekly ? 2 : 1 };
        panel.Children.Add(GroupCard(target.Name, mode));

        var date = new DatePicker { SelectedDate = existing?.Weekly == true && initial < now ? now.Date : initial.Date };
        TextBox Clock(DateTime t) => new() { Text = t.ToString("HH:mm:ss"), Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
        var startClock = Clock(initial);
        var endDate = new DatePicker { SelectedDate = end.Date };
        var endClock = Clock(end);
        var unlimited = new CheckBox { Content = "结束时间不限", IsChecked = existing != null && existing.End == null, Margin = new Thickness(0, 8, 0, 8) };
        var dates = new StackPanel();
        dates.Children.Add(FieldLabel("开始日期")); dates.Children.Add(date);
        dates.Children.Add(FieldLabel("开始时间")); dates.Children.Add(startClock);
        var weekdays = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) };
        var checks = WeekCn.Select((name, i) => new CheckBox { Content = "周" + name, Margin = new Thickness(0, 4, 10, 4),
            IsChecked = existing?.Weekly != true || (existing.Days & (1 << i)) != 0 }).ToArray();
        foreach (var check in checks) weekdays.Children.Add(check);
        dates.Children.Add(weekdays);
        dates.Children.Add(unlimited);
        var endFields = new StackPanel();
        endFields.Children.Add(endDate);
        endFields.Children.Add(FieldLabel("结束时间")); endFields.Children.Add(endClock);
        dates.Children.Add(endFields);
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        dates.Children.Add(note);
        var interval = GroupCard("可运行时间段", dates);
        panel.Children.Add(interval);
        var conflict = new ComboBox { ItemsSource = new[] { "已有运行时跳过", "停止已有运行后启动" }, SelectedIndex = existing?.Interrupt == true ? 1 : 0 };
        var busy = GroupCard("开始时工作台已有方案运行", conflict);
        panel.Children.Add(busy);
        void Refresh()
        {
            interval.Visibility = busy.Visibility = mode.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            weekdays.Visibility = mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            endFields.Visibility = unlimited.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
            endDate.Visibility = mode.SelectedIndex == 2 ? Visibility.Collapsed : Visibility.Visible;
            note.Text = unlimited.IsChecked == true ? "按方案自身逻辑结束。此时间段没有结束边界。" :
                mode.SelectedIndex == 2 ? "结束时间早于开始时间时跨至次日。到点强制停止。" : "到达结束日期与时间时强制停止。";
        }
        Refresh();
        mode.SelectionChanged += (_, _) => Refresh();
        unlimited.Checked += (_, _) => Refresh(); unlimited.Unchecked += (_, _) => Refresh();
        var ok = new Button { Content = "保存定时", IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        var cancel = new Button { Content = "取消", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        var layout = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(buttons, Dock.Bottom); layout.Children.Add(buttons); layout.Children.Add(MakeScrollHost(panel));
        win.Content = layout;
        ok.Click += (_, _) =>
        {
            try
            {
                PlanSchedule? rule = null;
                if (mode.SelectedIndex != 0)
                {
                    static TimeSpan ReadTime(TextBox field)
                    {
                        if (!TimeSpan.TryParseExact(field.Text.Trim(), new[] { @"hh\:mm", @"hh\:mm\:ss" }, CultureInfo.InvariantCulture, out var value))
                            throw new InvalidOperationException("时间格式为 HH:mm 或 HH:mm:ss。");
                        return value;
                    }
                    bool weekly = mode.SelectedIndex == 2;
                    var start = (date.SelectedDate ?? throw new InvalidOperationException("请选择开始日期。")).Date + ReadTime(startClock);
                    if (!weekly && start <= DateTime.Now) throw new InvalidOperationException("一次性定时须晚于当前时间。");
                    DateTime? until = null;
                    if (unlimited.IsChecked != true)
                    {
                        var finish = (weekly ? start.Date : endDate.SelectedDate ?? throw new InvalidOperationException("请选择结束日期。")) + ReadTime(endClock);
                        if (weekly && finish < start) finish = finish.AddDays(1);
                        until = finish;
                    }
                    int days = 0;
                    for (int i = 0; i < 7; i++) if (checks[i].IsChecked == true) days |= 1 << i;
                    rule = new(start, until, weekly, days, conflict.SelectedIndex == 1);
                    if (!rule.IsValid) throw new InvalidOperationException("请检查星期选择与起止时间，结束必须晚于开始。");
                }
                if (StoreSchedule(target, rule)) win.DialogResult = true;
            }
            catch (Exception ex) { ThemedDialog.Show(ex.Message, "定时设置", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        win.ShowDialog();
    }

    private bool StoreSchedule(MacroPlan target, PlanSchedule? rule)
    {
        if (!_plans.Contains(target) || _plan != target || !RequireIdle("设置定时")) return false;
        var clash = _schedules.FirstOrDefault(pair => pair.Key != target && rule?.Overlaps(pair.Value, DateTime.Now) == true);
        if (clash.Key != null)
        {
            ThemedDialog.Show($"与方案「{clash.Key.Name}」的定时时间段重叠。请调整时间后再保存。", "定时冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (rule != null && string.IsNullOrEmpty(target.LocalScheduleId))
        {
            if (!EnsureCurrentPlanClean() || _plan != target) return false;
            target.LocalScheduleId = Guid.NewGuid().ToString("N");
            if (!Save()) { target.LocalScheduleId = ""; RecomputeDirty(target); return false; }
        }
        var before = _doc.PlanSchedules;
        var updated = new Dictionary<string, PlanSchedule>(before);
        if (rule == null) updated.Remove(target.LocalScheduleId ?? "");
        else updated[target.LocalScheduleId] = rule;
        var legacy = PlanSnapshot.IsScheduledTarget(_doc, target, _plans);
        var oldMode = _doc.ScheduleMode;
        if (legacy) _doc.ScheduleMode = "";
        _doc.PlanSchedules = updated;
        if (!Storage.SaveSettings(_doc))
        {
            _doc.PlanSchedules = before;
            _doc.ScheduleMode = oldMode;
            ThemedDialog.Show("定时设置未能保存，已保留原设置。", "保存失败");
            return false;
        }
        RefreshScheduleMark();
        return true;
    }
}
