using System;
using TDebug;
using DebugLog = TDebug.TDebug;

namespace TQA.Editor
{
    internal enum TaskLogState { Drained, More, Pending, CaptureChanged, Reset, Dropped, Gap }

    internal sealed class TaskLogCursor
    {
        // 本轮开始时的历史代次。
        internal string Generation { get; } = DebugLog.HistoryGeneration;
        // 本轮开始前已提交的最后序号。
        internal long Baseline { get; } = DebugLog.HistoryWritten;
        // 已读取或跳过的最后序号。
        internal long Seen { get; private set; }
        // 实际交给匹配器的记录数，不包含覆盖造成的缺口。
        internal long Scanned { get; private set; }
        // 本轮相对基线增加的丢弃数。
        internal int Dropped => DebugLog.DroppedLogCount - _dropped;

        // 当前轮次起点的丢弃计数。
        private readonly int _dropped = DebugLog.DroppedLogCount;
        // 当前轮次起点的采集阈值。
        private readonly int _minimumLevel = DebugLog.CaptureMinLevel;
        // 当前轮次起点的默认级别。
        private readonly int _defaultLevel = DebugLog.DefaultLevel;

        // 在主线程上的干净历史边界建立增量游标。
        internal TaskLogCursor()
        {
            if (!DebugLog.Enabled)
                throw new InvalidOperationException("TDebug 采集已关闭");
            if (_minimumLevel > _defaultLevel)
                throw new InvalidOperationException("TDebug 默认级别低于历史采集阈值");
            if (DebugLog.PendingCount != 0)
                throw new InvalidOperationException("TDebug 有待提交日志");
            Seen = Baseline;
        }

        // 读取固定预算内的记录。访问者只消费内容，不能修改采集状态或历史。
        internal TaskLogState Drain(int budget, Action<long, LoggerSnapshot> visit)
        {
            if (budget < 1)
                throw new ArgumentOutOfRangeException(nameof(budget));
            if (Generation != DebugLog.HistoryGeneration)
                return TaskLogState.Reset;

            long last = DebugLog.HistoryWritten;
            long first = last - DebugLog.HistoryCount + 1;
            bool gap = Seen + 1 < first;
            if (gap)
                Seen = first - 1;
            long end = Seen + Math.Min(last - Seen, budget);
            while (Seen < end)
            {
                long next = Seen + 1;
                visit(next, DebugLog.GetHistory((int)(next - first)));
                Seen = next;
                Scanned++;
            }

            // 可用记录仍交给判定器，已证实的反例可以优先于同时发现的缺口结算。
            if (gap)
                return TaskLogState.Gap;
            if (Dropped != 0)
                return TaskLogState.Dropped;
            if (!DebugLog.Enabled || _minimumLevel != DebugLog.CaptureMinLevel || _defaultLevel != DebugLog.DefaultLevel)
                return TaskLogState.CaptureChanged;
            if (Seen < last)
                return TaskLogState.More;
            if (DebugLog.PendingCount != 0)
                return TaskLogState.Pending;
            return TaskLogState.Drained;
        }
    }
}
