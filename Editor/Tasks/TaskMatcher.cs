using System;
using TDebug;

namespace TQA.Editor
{
    internal sealed class TaskMatcher
    {
        // 运行时用的不可变步骤定义。
        private readonly StepPlan _step;
        // 各叶子的锁存匹配计数。
        private readonly int[] _counts;
        // 顺序判据下一个待匹配的位置。
        private int _index;
        // 最后已消费的序号，初始值排除动作前历史。
        private long _seen;
        // 第一个命中 noLog 过滤器的序号。
        internal long? Forbidden { get; private set; }

        // 在实际动作边界创建一次新的匹配状态。
        internal TaskMatcher(StepPlan step, long actionBaseline)
        {
            _step = step;
            _counts = new int[step.Logs.Count];
            _seen = actionBaseline;
        }

        // 项目状态以外的日志条件可以在本步内锁存。
        internal bool Satisfied(Func<TaskSampleRule, bool> sample = null)
        {
            if (_step.Rule == TaskRuleKind.NoLog)
                return !Forbidden.HasValue;
            if (_step.Rule == TaskRuleKind.Sequence)
                return _index == _counts.Length;

            bool any = _step.Rule == TaskRuleKind.Any;
            bool result = !any;
            for (int i = 0, count = _counts.Length; i < count; i++)
            {
                LogRule rule = _step.Logs[i];
                bool matched = rule.Sample == null ? _counts[i] >= rule.Count : sample(rule.Sample);
                result = any ? result | matched : result & matched;
            }
            return result;
        }

        // 在本步窗口内消费一个序号，返回其是否提供新的匹配证据。
        internal bool Accept(long sequence, LoggerSnapshot row)
        {
            if (sequence <= _seen)
                return false;

            _seen = sequence;
            switch (_step.Rule)
            {
                case TaskRuleKind.NoLog:
                    if (Forbidden.HasValue)
                        return false;
                    if (!_step.Logs[0].Match(row))
                        return false;
                    Forbidden = sequence;
                    return true;
                case TaskRuleKind.Sequence:
                    if (_index == _counts.Length)
                        return false;
                    if (!_step.Logs[_index].Match(row))
                        return false;
                    _index++;
                    return true;
                default:
                    bool matched = false;
                    for (int i = 0, count = _counts.Length; i < count; i++)
                    {
                        LogRule rule = _step.Logs[i];
                        if (rule.Sample != null || _counts[i] >= rule.Count)
                            continue;
                        if (!rule.Match(row))
                            continue;
                        _counts[i]++;
                        matched = true;
                    }
                    return matched;
            }
        }
    }

    internal sealed class ObservationWindow
    {
        // 本步连续满足全部必要条件的起点。
        private long? _sinceMs;

        // 重置中断的观察期，只在日志已消费完毕后允许结算。
        internal bool Ready(long nowMs, int observeMs, bool inputDone, bool satisfied, bool drained)
        {
            if (!inputDone)
            {
                _sinceMs = null;
                return false;
            }
            if (!satisfied)
            {
                _sinceMs = null;
                return false;
            }

            _sinceMs ??= nowMs;
            return drained && nowMs - _sinceMs.Value >= observeMs;
        }
    }
}
