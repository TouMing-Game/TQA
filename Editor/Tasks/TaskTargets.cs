using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace TQA.Editor
{
    /// <summary>为项目适配器提供登记可观测 Unity 界面及业务标量的主线程入口。</summary>
    public static class TaskTargets
    {
        // 稳定别名的字符约束。
        private static readonly Regex Alias = new Regex(@"\A[a-zA-Z][a-zA-Z0-9._-]{0,79}\z");
        // 只保存适配器解析函数，不留存场景对象。
        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        internal sealed class Entry : IDisposable
        {
            // 注册别名。
            internal string Id { get; }
            // UI 或 state。
            internal string Kind { get; }
            // 状态字段的原生标量类型。
            internal Type ValueType { get; }
            // 支持的检查字段。
            internal IReadOnlyList<string> Checks { get; }
            // 每次取样时的解析及读取函数。
            private readonly Func<JToken> _read;

            // 冻结可发现的能力与取样入口。
            internal Entry(string id, string kind, Type valueType, Func<JToken> read, string[] checks)
            {
                Id = id;
                Kind = kind;
                ValueType = valueType;
                _read = read;
                Checks = Array.AsReadOnly(checks);
            }

            // 将解析失败与未挂载区分开。
            internal TaskSample Read()
            {
                try
                {
                    JToken result = _read();
                    return new TaskSample(result, result == null ? "TARGET_MISSING" : null);
                }
                catch (TaskTargetException error)
                {
                    return new TaskSample(null, error.Code);
                }
                catch (Exception)
                {
                    return new TaskSample(null, "TARGET_READ_ERROR");
                }
            }

            // 只注销本次注册，旧订阅不能删掉新的注册者。
            public void Dispose()
            {
                if (Entries.TryGetValue(Id, out Entry current) && current == this)
                    Entries.Remove(Id);
            }
        }

        /// <summary>登记界面控件的可选文本与可交互检查。未挂载时由解析函数返回 null。</summary>
        public static IDisposable RegisterUi(string id, Func<RectTransform> resolve,
            Func<string> readText = null, Func<bool> canInteract = null)
        {
            if (resolve == null)
                throw new ArgumentNullException(nameof(resolve));
            var checks = new string[1 + (readText == null ? 0 : 1) + (canInteract == null ? 0 : 1)];
            checks[0] = "active";
            if (readText != null)
                checks[1] = "text";
            if (canInteract != null)
                checks[^1] = "interactable";
            return Add(new Entry(id, "ui", typeof(JObject), () =>
            {
                RectTransform root = resolve();
                if (root == null)
                    return null;
                var result = new JObject { ["active"] = root.gameObject.activeInHierarchy };
                if (readText != null)
                    result["text"] = readText() ?? throw new InvalidOperationException("没有可读文本");
                if (canInteract != null)
                    result["interactable"] = root.gameObject.activeInHierarchy && canInteract();
                return result;
            }, checks));
        }

        /// <summary>登记一个显式授权读取的标量字段。</summary>
        public static IDisposable RegisterState<T>(string id, Func<T> read)
        {
            if (read == null)
                throw new ArgumentNullException(nameof(read));
            Type type = typeof(T);
            if (type != typeof(string) && type != typeof(bool) && type != typeof(int) && type != typeof(long)
                && type != typeof(float) && type != typeof(double))
                throw new ArgumentException("需要字符串、布尔或数值标量", nameof(T));
            return Add(new Entry(id, "state", type, () =>
            {
                var value = new JValue(read());
                if (value.Type == JTokenType.Null)
                    return null;
                if (value.Type == JTokenType.Float && !TaskSample.IsFinite((double)value))
                    throw new InvalidOperationException("状态数值必须有限");
                return value;
            }, new[] { "equals" }));
        }

        // 拒绝不符合格式的别名与重复注册。
        private static IDisposable Add(Entry entry)
        {
            if (entry.Id == null || !Alias.IsMatch(entry.Id))
                throw new ArgumentException("目标别名无效");
            if (!Entries.TryAdd(entry.Id, entry))
                throw new ArgumentException("目标别名已注册 " + entry.Id);
            return entry;
        }

        // 用白名单查找精确别名。
        internal static Entry Find(string id) => Entries.TryGetValue(id, out Entry entry) ? entry : null;

        // 输出明确注册的字段及状态，不遍历场景结构。
        internal static JObject[] Inspect() => Entries.Values
            .OrderBy(entry => entry.Id, StringComparer.Ordinal)
            .Select(Describe)
            .ToArray();

        // 生成可发现的字段名、检查项、可用性以及白名单值。
        private static JObject Describe(Entry entry)
        {
            TaskSample sample = entry.Read();
            return new JObject
            {
                ["id"] = entry.Id, ["kind"] = entry.Kind,
                ["valueType"] = entry.ValueType.Name, ["supportedChecks"] = new JArray(entry.Checks),
                ["available"] = sample.Reason == null, ["reason"] = sample.Reason,
                ["value"] = sample.Value
            };
        }
    }

    /// <summary>允许项目解析器声明未挂载或命中多个候选。</summary>
    public sealed class TaskTargetException : Exception
    {
        // 可在报告中返回的有限错误码。
        internal string Code { get; }

        /// <summary>按是否存在多个候选选择目标诊断。</summary>
        public TaskTargetException(bool ambiguous)
        {
            Code = ambiguous ? "AMBIGUOUS_TARGET" : "TARGET_MISSING";
        }
    }
}
