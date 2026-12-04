using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace MacroPilot.Models;

/// <summary>一个方案：一组按顺序执行的动作，方案本身可整体循环。</summary>
public sealed class MacroPlan : INotifyPropertyChanged, IRunCondition
{
    private string _name = "新方案";
    public string Name { get => _name; set { if (_name != value) { _name = value; Raise(nameof(Name)); } } }

    public string LocalScheduleId { get; set; } = "";

    public int LoopCount { get; set; } = 1;      // 0=无限
    // 动作执行失败时立即暂停（默认开）。例外：动作自身设了「运行失败后」监听 → 失败交由监听处理、不暂停。
    public bool PauseOnFail { get; set; } = true;
    public int LoopDelayMs { get; set; }         // 每圈之间的延时（始终以毫秒存储）
    public int LoopDelayUnit { get; set; }       // 仅 UI 显示单位：0=毫秒 1=秒 2=分钟 3=小时

    // 方案级运行条件（对整个方案生效）。字段与动作级完全一致（见 IRunCondition），
    // 因此时间段 / 图片出现两类条件两级通用，编辑界面与执行判定也是同一份代码。
    // 多条件（v0.4）：条件列表 + 与/或。历史存档的单条字段（下方 RunConditionXxx）由
    // RunCondition.Normalize 并入本列表后清空，因此新存档里只会出现这两个属性。
    public System.Collections.Generic.List<ConditionItem> RunConditions { get; set; } = new();
    public string RunConditionLogic { get; set; } = "And";

    public string RunConditionType { get; set; } = "";
    public bool RunConditionInvert { get; set; }
    public int? RunConditionStartMinute { get; set; }
    public int? RunConditionEndMinute { get; set; }
    public string RunConditionImage { get; set; } = "";
    public string RunConditionMonitor { get; set; } = "";
    public int RunConditionRectX { get; set; }
    public int RunConditionRectY { get; set; }
    public int RunConditionRectW { get; set; }
    public int RunConditionRectH { get; set; }
    public double RunConditionThreshold { get; set; } = 0.9;
    // 重复检查（详见 IRunCondition）：间隔默认 1000ms，次数 0=不限。旧 JSON 无这些键时取此处默认值，行为不变。
    public bool RunConditionRetry { get; set; }
    public int RunConditionRetryIntervalMs { get; set; } = 1000;
    public int RunConditionRetryIntervalUnit { get; set; }
    public int RunConditionRetryMax { get; set; }
    public int RunConditionRetryTimeoutMs { get; set; }        // 0=不限时长
    public int RunConditionRetryTimeoutUnit { get; set; } = 1; // 默认按"秒"显示
    [JsonIgnore] public bool HasRunCondition => RunCondition.Has(this);


    public ObservableCollection<MacroStep> Steps { get; set; } = new();

    // 仅 UI：本机是否为该方案配置了定时。
    private bool _isScheduled;
    [JsonIgnore] public bool IsScheduled { get => _isScheduled; set { if (_isScheduled != value) { _isScheduled = value; Raise(nameof(IsScheduled)); } } }

    // 仅 UI：未保存标记
    private bool _dirty;
    [JsonIgnore] public bool Dirty { get => _dirty; set { if (_dirty != value) { _dirty = value; Raise(nameof(Dirty)); } } }

    // 仅 UI：上次保存时该方案的 JSON 快照，用于按内容比较计算"是否有未保存修改"（撤销回到已保存内容即不再标脏）。
    [JsonIgnore] public string? SavedSnapshot { get; set; }

    /// <summary>复制全部持久化内容，供运行、剪贴板、撤销与放弃修改共用。UI 状态不随副本传播。</summary>
    public MacroPlan Clone()
    {
        var copy = new MacroPlan();
        copy.CopyFrom(this);
        return copy;
    }

    /// <summary>保留方案与 Steps 集合身份，完整恢复内容；子动作和条件均为独立副本。</summary>
    public void CopyFrom(MacroPlan source)
    {
        // 先备好子树，避免 source == this 时清空了待复制的内容。
        var steps = new System.Collections.Generic.List<MacroStep>();
        foreach (var step in source.Steps) steps.Add(step.Clone());
        Name = source.Name;
        LocalScheduleId = source.LocalScheduleId;
        LoopCount = source.LoopCount;
        LoopDelayMs = source.LoopDelayMs;
        LoopDelayUnit = source.LoopDelayUnit;
        PauseOnFail = source.PauseOnFail;
        if (!ReferenceEquals(source, this)) RunCondition.Copy(source, this);
        Steps.Clear();
        foreach (var step in steps) Steps.Add(step);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
