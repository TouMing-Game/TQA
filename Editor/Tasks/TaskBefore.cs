using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TQA.Editor
{
    internal sealed class SignalRule
    {
        // 游戏代码使用的信号名称。
        internal string Name { get; }
        // 空值代表一次性触发，其他值代表持续状态的预期值。
        internal bool? Expected { get; }
        // 区分同名的状态目标与信号，便于在报告中定位。
        internal string Key { get; }

        // 在编译时固定信号的类型、名称和期望值。
        internal SignalRule(string name, bool? expected)
        {
            Name = name;
            Expected = expected;
            Key = (expected.HasValue ? "bool:" : "trigger:") + name;
        }

        // 只读取并记录当前状态，不在采样时消费触发。
        internal bool Matches(JObject values, JArray missing, out Signals.Entry trigger)
        {
            Signals.Entry entry = Signals.Find(Name);
            string reason = null;
            if (entry == null)
                reason = "SIGNAL_UNDEFINED";
            else if (entry.IsTrigger == Expected.HasValue)
                reason = "SIGNAL_TYPE_MISMATCH";

            values[Key] = new JObject
            {
                ["frame"] = Time.frameCount, ["value"] = entry?.Value,
                ["lastFrame"] = entry?.Frame, ["reason"] = reason
            };
            bool matched = reason == null && entry.Value == (Expected ?? true);
            if (!matched)
                missing.Add(Key);
            trigger = matched && entry.IsTrigger ? entry : null;
            return matched;
        }
    }

    internal sealed class TaskBefore
    {
        // 仅保留本次整组判定通过且被选中的触发，跨帧重新取样。
        private readonly List<Signals.Entry> _selected = new();

        // all 等待全部成立，any 按配置顺序选择首个命中分支，仍记录其余取样。
        internal bool Evaluate(StepPlan step, Func<TaskSampleRule, bool> sample, JObject values, JArray missing)
        {
            _selected.Clear();
            bool any = step.BeforeKind == TaskRuleKind.Any;
            bool satisfied = !any;
            foreach (LogRule rule in step.Before)
            {
                Signals.Entry trigger = null;
                bool matched = rule.Signal == null
                    ? sample(rule.Sample)
                    : rule.Signal.Matches(values, missing, out trigger);
                if (trigger != null && (!any || !satisfied) && !_selected.Contains(trigger))
                    _selected.Add(trigger);
                satisfied = any ? satisfied || matched : satisfied && matched;
            }
            if (!satisfied)
                _selected.Clear();
            return satisfied;
        }

        // 仅在最后一次判定与实际动作之间同步调用，取消或日志等待均不消费。
        internal void Consume(JObject step)
        {
            if (_selected.Count == 0)
                return;
            var names = new JArray();
            foreach (Signals.Entry trigger in _selected)
            {
                Signals.Consume(trigger);
                names.Add(trigger.Name);
            }
            step["consumedTriggers"] = names;
            _selected.Clear();
        }
    }
}
