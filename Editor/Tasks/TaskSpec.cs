using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using TDebug;

namespace TQA.Editor
{
    internal enum TaskActionKind { Observe, PressKey, PressButton, Tap, PlayClip }
    internal enum TaskRuleKind { All, Any, Sequence, NoLog }

    // 定义编译器所处发布阶段支持的动作与条件。
    internal sealed class CapabilitySet
    {
        // 首版日志任务支持的动作。
        internal static readonly CapabilitySet Logs = new CapabilitySet();

        // 检查动作是否在当前能力范围内。
        internal bool Supports(TaskActionKind action) => Enum.IsDefined(typeof(TaskActionKind), action);
    }

    internal sealed class TaskPlan
    {
        // 任务名称。
        internal string Name { get; }
        // 从接收运行起计算的总时限，单位毫秒。
        internal int TimeoutMs { get; }
        // 按定义顺序执行的步骤。
        internal IReadOnlyList<StepPlan> Steps { get; }
        // 对整个运行新增日志生效的禁止条件。
        internal IReadOnlyList<Predicate<LoggerSnapshot>> FailOn { get; }

        // 从编译结果复制执行数据。
        internal TaskPlan(string name, int timeoutMs, StepPlan[] steps, Predicate<LoggerSnapshot>[] failOn)
        {
            Name = name;
            TimeoutMs = timeoutMs;
            Steps = Array.AsReadOnly((StepPlan[])steps.Clone());
            FailOn = Array.AsReadOnly((Predicate<LoggerSnapshot>[])failOn.Clone());
        }
    }

    internal sealed class StepPlan
    {
        // 任务内唯一的步骤标识。
        internal string Id { get; }
        // 动作描述。
        internal ActionPlan Action { get; }
        // 日志规则的组合语义。
        internal TaskRuleKind Rule { get; }
        // 顺序与匹配次数已经固定的日志条件。
        internal IReadOnlyList<LogRule> Logs { get; }
        // 动作前需要在同一次采样满足的条件。
        internal IReadOnlyList<LogRule> Before { get; }
        // 前置条件的合取或析取方式。
        internal TaskRuleKind BeforeKind { get; }
        // 从进入步骤计算的时限，单位毫秒。
        internal int TimeoutMs { get; }
        // 条件成立后的持续观察时间，单位毫秒。
        internal int ObserveMs { get; }

        // 冻结步骤动作、判据和计时约束。
        internal StepPlan(string id, ActionPlan action, TaskRuleKind rule, LogRule[] logs,
            int timeoutMs, int observeMs, LogRule[] before, TaskRuleKind beforeKind)
        {
            Id = id;
            Action = action;
            Rule = rule;
            Logs = Array.AsReadOnly((LogRule[])logs.Clone());
            Before = Array.AsReadOnly((LogRule[])before.Clone());
            BeforeKind = beforeKind;
            TimeoutMs = timeoutMs;
            ObserveMs = observeMs;
        }
    }

    internal readonly struct ActionPlan
    {
        // 执行的动作种类。
        internal TaskActionKind Kind { get; }
        // 按键或手柄按键名称。
        internal string Input { get; }
        // 从画幅左上角计算的归一化横坐标。
        internal float X { get; }
        // 从画幅左上角计算的归一化纵坐标。
        internal float Y { get; }
        // 点按持续时间，单位毫秒。
        internal int DurationMs { get; }

        // 保存经过验证的动作参数。
        internal ActionPlan(TaskActionKind kind, int durationMs = 0, string input = null, float x = 0, float y = 0)
        {
            Kind = kind;
            DurationMs = durationMs;
            Input = input;
            X = x;
            Y = y;
        }
    }

    internal readonly struct LogRule
    {
        // 对原始快照执行的精确过滤器。
        internal Predicate<LoggerSnapshot> Match { get; }
        // 当前帧验证的状态条件，为空时使用日志谓词。
        internal TaskSampleRule Sample { get; }
        // 仅前置条件允许读取运行时信号。
        internal SignalRule Signal { get; }
        // 判据成立所需的最少匹配数。
        internal int Count { get; }

        // 保存编译后的过滤器和最少次数。
        internal LogRule(Predicate<LoggerSnapshot> match, int count, TaskSampleRule sample = null, SignalRule signal = null)
        {
            Match = match;
            Sample = sample;
            Signal = signal;
            Count = count;
        }
    }

    internal sealed class TaskCompilation
    {
        // 有效时可用于运行的任务计划。
        internal TaskPlan Plan { get; }
        // 指向原始 JSON 字段的结构化问题。
        private readonly JArray _issues;
        // 提供独立的诊断副本给调用方。
        internal JArray Issues => (JArray)_issues.DeepClone();

        // 返回计划或错误，调用方不能修改正在执行的计划。
        internal TaskCompilation(TaskPlan plan, JArray issues)
        {
            Plan = plan;
            _issues = (JArray)issues.DeepClone();
        }
    }
}
