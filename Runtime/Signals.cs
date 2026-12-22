using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using UnityEngine;
using Conditional = System.Diagnostics.ConditionalAttribute;

[assembly: InternalsVisibleTo("TQA.Editor")]
[assembly: InternalsVisibleTo("TQA.Tests.Editor")]

namespace TQA
{
    /// <summary>游戏主线程发布的测试信号。非编辑器构建会移除调用及参数求值。</summary>
    public static class Signals
    {
        // 设置持续状态，跨任务保留，直到再次设置或结束播放。
        [Conditional("UNITY_EDITOR")]
        public static void SetBool(string name, bool value)
        {
#if UNITY_EDITOR
            Entry entry = Get(name, false);
            if (entry.Frame.HasValue && entry.Value == value)
                return;
            entry.Frame = Time.frameCount;
            entry.Value = value;
            Version++;
#endif
        }

        // 标记一次待消费事件，连续触发只保留最近一次。
        [Conditional("UNITY_EDITOR")]
        public static void SetTrigger(string name)
        {
#if UNITY_EDITOR
            Entry entry = Get(name, true);
            entry.Frame = Time.frameCount;
            entry.Value = true;
            entry.ConsumedFrame = null;
            Version++;
#endif
        }

        // 主动撤销未消费的触发，不产生消费记录。
        [Conditional("UNITY_EDITOR")]
        public static void ResetTrigger(string name)
        {
#if UNITY_EDITOR
            Entry entry = Get(name, true);
            if (!entry.Value)
                return;
            entry.Value = false;
            Version++;
#endif
        }

#if UNITY_EDITOR
        internal sealed class Entry
        {
            // 首次写入确定的名称。
            internal readonly string Name;
            // 同名信号在一次播放中不能改变类型。
            internal readonly bool IsTrigger;
            // 持续布尔值或尚未消费的触发标记。
            internal bool Value;
            // 最近一次值变化或触发的游戏帧。
            internal int? Frame;
            // 最近一次触发被消费的游戏帧。
            internal int? ConsumedFrame;

            // 固定类型，未触发的事件没有帧号。
            internal Entry(string name, bool trigger)
            {
                Name = name;
                IsTrigger = trigger;
            }
        }

        // 与任务定义共用的名称格式。
        private static readonly Regex ValidName = new Regex(@"\A[a-zA-Z][a-zA-Z0-9._-]{0,79}\z");
        // 播放会话内的信号表，不持有游戏对象。
        private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
        // 监视页仅在数据变化时重绘。
        internal static int Version { get; private set; }
        // 主线程只读枚举，不消费触发。
        internal static IEnumerable<Entry> All => Entries.Values;

        // 查询时不创建条目，缺失值不能等同于 false。
        internal static Entry Find(string name) => Entries.TryGetValue(name, out Entry entry) ? entry : null;

        // 运行时写入与定义校验使用相同的命名规则。
        internal static bool IsValidName(string name) => name != null && ValidName.IsMatch(name);

        // 已登记字段直接复用，避免每帧重复校验名称。
        private static Entry Get(string name, bool trigger)
        {
            Entry entry = Find(name);
            if (entry != null)
            {
                if (entry.IsTrigger != trigger)
                    throw new ArgumentException("信号类型冲突 " + name, nameof(name));
                return entry;
            }
            if (!IsValidName(name))
                throw new ArgumentException("信号名称无效 " + name, nameof(name));
            entry = new Entry(name, trigger);
            Entries.Add(name, entry);
            Version++;
            return entry;
        }

        // 仅在运行被接受时清理旧触发，后续步骤可使用本轮较早发出的信号。
        internal static void BeginRun()
        {
            foreach (Entry entry in Entries.Values)
            {
                if (entry.IsTrigger)
                    entry.Value = false;
            }
            Version++;
        }

        // 主线程在动作放行时消费已选定的触发。
        internal static void Consume(Entry entry)
        {
            entry.Value = false;
            entry.ConsumedFrame = Time.frameCount;
            Version++;
        }

        // 关闭域重载时也要隔离不同播放会话。
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void Clear()
        {
            Entries.Clear();
            Version++;
        }

        // 等游戏对象的退出回调执行完毕后再清空监视数据。
        [UnityEditor.InitializeOnLoadMethod]
        private static void WatchPlayMode()
        {
            UnityEditor.EditorApplication.playModeStateChanged += state =>
            {
                if (state == UnityEditor.PlayModeStateChange.EnteredEditMode)
                    Clear();
            };
        }
#endif
    }
}
