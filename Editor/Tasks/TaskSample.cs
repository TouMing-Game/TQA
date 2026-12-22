using System;
using Newtonsoft.Json.Linq;

namespace TQA.Editor
{
    internal readonly struct TaskSample
    {
        // 当前帧的纯数据值。
        internal JToken Value { get; }
        // 当前字段不可用时的原因。
        internal string Reason { get; }

        // 区分未加载目标与可用的布尔 false 或空字符串。
        internal TaskSample(JToken value, string reason)
        {
            Value = value;
            Reason = reason;
        }

        // 排除不具备稳定比较语义的浮点值。
        internal static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    }

    internal sealed class TaskSampleRule
    {
        // 编译时验证通过的目标注册项。
        internal TaskTargets.Entry Target { get; }
        // 冻结的预期值，外部不能修改。
        private readonly JToken _expected;

        // 在定义编译阶段复制期望值。
        internal TaskSampleRule(TaskTargets.Entry target, JToken expected)
        {
            Target = target;
            _expected = expected.DeepClone();
        }

        // 返回用于报告的独立期望值。
        internal JToken Expected() => _expected.DeepClone();

        // 按条目声明类型比较当前采样。UI 检查只比较显式指定的字段。
        internal bool Matches(TaskSample sample)
        {
            if (sample.Reason != null)
                return false;
            if (_expected is JObject fields)
            {
                foreach (JProperty field in fields.Properties())
                {
                    if (!JToken.DeepEquals(field.Value, sample.Value[field.Name]))
                        return false;
                }
                return true;
            }

            Type type = Target.ValueType;
            if (type == typeof(float))
                return (float)sample.Value == (float)_expected;
            if (type == typeof(double))
                return (double)sample.Value == (double)_expected;
            if (type == typeof(int) || type == typeof(long))
            {
                if (_expected.Type == JTokenType.Integer)
                    return (long)sample.Value == (long)_expected;
                decimal expected = (decimal)_expected;
                return (long)sample.Value == expected;
            }
            return JToken.DeepEquals(sample.Value, _expected);
        }
    }
}
