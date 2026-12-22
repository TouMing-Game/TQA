using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using TControl;
using TDebug;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.Pool;

namespace TQA.Editor
{
    internal sealed class TaskCompiler
    {
        // 日志谓词只允许使用这些字段。
        private static readonly string[] FilterFields =
            { "types", "tag", "file", "method", "block", "messageEquals", "messageContains" };

        // 步骤标识使用固定且可跨协议传输的字符集。
        private static readonly Regex StepId = new Regex(@"\A[a-zA-Z][a-zA-Z0-9._-]*\z");

        // 默认禁止的日志类型。
        private static readonly LogType[] DefaultFailOn = { LogType.Error, LogType.Exception, LogType.Assert };

        // 当前发布阶段的能力。
        private readonly CapabilitySet _available;
        // 收集所有可独立定位的校验问题。
        private readonly JArray _issues = new JArray();

        // 每次编译独立累积问题。
        private TaskCompiler(CapabilitySet available) => _available = available;

        // 校验完整定义，成功时生成与原始 JSON 无共享状态的执行计划。
        internal static TaskCompilation Compile(JObject spec, CapabilitySet available)
        {
            var compiler = new TaskCompiler(available);
            TaskPlan plan = compiler.ReadTask(spec);
            return new TaskCompilation(compiler._issues.Count == 0 ? plan : null, compiler._issues);
        }

        // 校验任务头、禁止规则和所有步骤。
        private TaskPlan ReadTask(JObject spec)
        {
            if (spec == null)
            {
                Issue("spec", "需要对象");
                return null;
            }

            Fields(spec, "", "version", "name", "timeoutMs", "steps", "failOn");
            Integer(spec["version"], "version", 1, 1);
            string name = Text(spec["name"], "name", 128);
            int timeout = Integer(spec["timeoutMs"], "timeoutMs", 100, 300000);
            JArray steps = ArrayValue(spec["steps"], "steps", 1, 64);
            var failOn = new Predicate<LoggerSnapshot>[] { row => Array.IndexOf(DefaultFailOn, row.LogType) >= 0 };
            if (spec["failOn"] != null)
            {
                JArray rules = ArrayValue(spec["failOn"], "failOn", 1, 8);
                failOn = new Predicate<LoggerSnapshot>[rules.Count];
                for (int i = 0, count = rules.Count; i < count; i++)
                    failOn[i] = ReadEvent(rules[i], $"failOn[{i}]", false).Match;
            }

            var plans = new StepPlan[steps.Count];
            HashSet<string> ids = HashSetPool<string>.Get();
            try
            {
                for (int i = 0, count = plans.Length; i < count; i++)
                    plans[i] = ReadStep(steps[i], $"steps[{i}]", timeout, ids);
            }
            finally
            {
                HashSetPool<string>.Release(ids);
            }

            if (_issues.Count == 0)
                CheckContradictions(spec);
            return new TaskPlan(name, timeout, plans, failOn);
        }

        // 检查必需日志是否完全落入一个禁止过滤器的覆盖范围。
        private void CheckContradictions(JObject spec)
        {
            bool defaultFailOn = spec["failOn"] == null;
            var defaults = new JArray("Error", "Exception", "Assert");
            JArray steps = (JArray)spec["steps"];
            for (int i = 0, count = steps.Count; i < count; i++)
            {
                var qa = (JObject)steps[i]["qa"];
                string path = $"steps[{i}].qa";
                if (qa["log"] != null)
                    CheckRequired((JObject)qa["log"], path + ".log");
                foreach (string key in new[] { "all", "sequence" })
                {
                    if (qa[key] is not JArray required)
                        continue;
                    for (int rule = 0, rules = required.Count; rule < rules; rule++)
                    {
                        if (required[rule]["log"] is JObject filter)
                            CheckRequired(filter, $"{path}.{key}[{rule}].log");
                    }
                }
            }

            // 默认集合与用户定义分别给出确切的冲突路径。
            void CheckRequired(JObject positive, string path)
            {
                if (defaultFailOn)
                {
                    if (TypesCovered(defaults, positive["types"] as JArray))
                        Issue(path, "所需日志同时被默认 failOn 禁止");
                    return;
                }

                var filters = (JArray)spec["failOn"];
                for (int i = 0, count = filters.Count; i < count; i++)
                {
                    var prohibition = (JObject)filters[i]["log"];
                    bool covered = true;
                    foreach (JProperty field in prohibition.Properties())
                    {
                        bool matches = field.Name == "types" ?
                            TypesCovered((JArray)field.Value, positive["types"] as JArray) :
                            JToken.DeepEquals(field.Value, positive[field.Name]);
                        if (!matches)
                        {
                            covered = false;
                            break;
                        }
                    }
                    if (covered)
                        Issue(path, $"所需日志同时被 failOn[{i}].log 禁止");
                }
            }
        }

        // 判断日志类型的正向集合是否被禁止集合完全涵盖。
        private static bool TypesCovered(JArray prohibited, JArray positive)
        {
            if (positive == null)
                return prohibited.Count == 5;
            foreach (JToken value in positive)
            {
                if (!prohibited.Any(candidate => JToken.DeepEquals(candidate, value)))
                    return false;
            }
            return true;
        }

        // 汇总单步参数、动作和日志判据的错误。
        private StepPlan ReadStep(JToken token, string path, int totalMs, HashSet<string> ids)
        {
            JObject step = ObjectValue(token, path);
            Fields(step, path, "id", "action", "qa", "timeoutMs", "observeMs", "before");
            string id = Text(step["id"], path + ".id", 80);
            if (id != null)
            {
                if (!StepId.IsMatch(id))
                    Issue(path + ".id", "步骤 ID 的字符无效");
                else if (!ids.Add(id))
                    Issue(path + ".id", "步骤 ID 重复");
            }

            TaskRuleKind beforeKind = TaskRuleKind.All;
            LogRule[] before = step["before"] == null ? Array.Empty<LogRule>() :
                ReadQa(step["before"], path + ".before", out beforeKind, true);

            int timeout = Integer(step["timeoutMs"], path + ".timeoutMs", 100, 120000);
            int observe = step["observeMs"] == null ? 0 :
                Integer(step["observeMs"], path + ".observeMs", 0, 30000);
            ActionPlan action = ReadAction(step["action"], path + ".action");
            LogRule[] logs = ReadQa(step["qa"], path + ".qa", out TaskRuleKind rule);

            if (rule == TaskRuleKind.NoLog && observe == 0)
                Issue(path + ".observeMs", "noLog 需要显式指定正数观察期");
            if (action.DurationMs + observe >= Math.Min(timeout, totalMs))
                Issue(path + ".timeoutMs", "可用时限必须大于动作时长与观察期之和");

            return new StepPlan(id, action, rule, logs, timeout, observe, before, beforeKind);
        }

        // 根据动作类型验证字段、范围和 TControl 枚举名。
        private ActionPlan ReadAction(JToken token, string path)
        {
            JObject action = ObjectValue(token, path);
            string type = Text(action["type"], path + ".type", 48);
            TaskActionKind kind;
            switch (type)
            {
                case "observe":
                    Fields(action, path, "type");
                    kind = TaskActionKind.Observe;
                    break;
                case "tap":
                    Fields(action, path, "type", "x", "y", "durationMs");
                    return CheckAction(new ActionPlan(TaskActionKind.Tap, Duration(action, path), x:
                        Coordinate(action["x"], path + ".x"), y: Coordinate(action["y"], path + ".y")), path);
                case "playClip":
                    Fields(action, path, "type", "source");
                    if (Text(action["source"], path + ".source", 16) != "current")
                        Issue(path + ".source", "只接受 current");
                    kind = TaskActionKind.PlayClip;
                    break;
                case "press":
                    Fields(action, path, "type", "key", "button", "durationMs");
                    bool gamepad = action["button"] != null;
                    if ((action["key"] != null) == gamepad)
                        Issue(path, "key 和 button 必须二选一");
                    string field = gamepad ? "button" : "key";
                    string input = Text(action[field], path + "." + field, 48);
                    CheckInput(input, gamepad, path + "." + field);
                    kind = gamepad ? TaskActionKind.PressButton : TaskActionKind.PressKey;
                    return CheckAction(new ActionPlan(kind, Duration(action, path), input), path);
                case "click":
                case "drag":
                    Issue(path + ".type", "当前阶段不支持鼠标输入", "UNSUPPORTED_CAPABILITY");
                    return default;
                default:
                    if (type != null)
                        Issue(path + ".type", "未知动作类型");
                    return default;
            }

            return CheckAction(new ActionPlan(kind), path);
        }

        // 验证当前发布阶段是否开放已解析的动作。
        private ActionPlan CheckAction(ActionPlan action, string path)
        {
            if (!_available.Supports(action.Kind))
                Issue(path + ".type", "当前阶段不支持该动作", "UNSUPPORTED_CAPABILITY");
            return action;
        }

        // 与 TControl 共用枚举名解析。
        private void CheckInput(string input, bool gamepad, string path)
        {
            if (input == null)
                return;
            try
            {
                if (gamepad)
                    Clip.Parse<GamepadButton>(input);
                else
                    Clip.Parse<Key>(input);
            }
            catch (InvalidDataException)
            {
                Issue(path, "TControl 不支持该输入名称");
            }
        }

        // 读取点按持续时间，省略时沿用 80 毫秒。
        private int Duration(JObject action, string path) => action["durationMs"] == null ? 80 :
            Integer(action["durationMs"], path + ".durationMs", 1, 10000);

        // 读取单条件或一层组合，并区分本阶段不支持的状态判据。
        private LogRule[] ReadQa(JToken token, string path, out TaskRuleKind kind, bool before = false)
        {
            JObject rule = ObjectValue(token, path);
            kind = TaskRuleKind.All;
            if (rule["log"] != null || rule["ui"] != null || rule["state"] != null)
                return new[] { ReadLeaf(rule, path, before) };
            if (before && (rule["bool"] != null || rule["trigger"] != null))
                return new[] { ReadLeaf(rule, path, true) };
            if (!before && rule["noLog"] != null)
            {
                Fields(rule, path, "noLog");
                kind = TaskRuleKind.NoLog;
                return new[] { new LogRule(ReadFilter(rule["noLog"], path + ".noLog"), 1) };
            }

            foreach (string field in new[] { "all", "any", "sequence" })
            {
                if (rule[field] == null)
                    continue;
                if (before && field == "sequence")
                    continue;
                Fields(rule, path, field);
                kind = field == "all" ? TaskRuleKind.All :
                    field == "any" ? TaskRuleKind.Any : TaskRuleKind.Sequence;
                JArray items = ArrayValue(rule[field], path + "." + field, 1, 16);
                var logs = new LogRule[items.Count];
                for (int i = 0, count = items.Count; i < count; i++)
                {
                    string itemPath = $"{path}.{field}[{i}]";
                    logs[i] = kind == TaskRuleKind.Sequence ? ReadEvent(items[i], itemPath, false) :
                        ReadLeaf(ObjectValue(items[i], itemPath), itemPath, before);
                }
                return logs;
            }

            Issue(path, before ? "需要 UI、状态或信号前置条件" : "需要日志、UI 或状态判据");
            return Array.Empty<LogRule>();
        }

        // 编译单个叶子并根据上下文限制可用类型。
        private LogRule ReadLeaf(JObject rule, string path, bool before)
        {
            if (rule["ui"] != null)
                return ReadSample(rule, "ui", path);
            if (rule["state"] != null)
                return ReadSample(rule, "state", path);
            if (!before)
                return ReadEvent(rule, path, true);
            if (rule["trigger"] != null)
            {
                Fields(rule, path, "trigger");
                return ReadSignal(rule["trigger"], path + ".trigger", null);
            }
            if (rule["bool"] != null)
            {
                Fields(rule, path, "bool");
                JObject value = ObjectValue(rule["bool"], path + ".bool");
                Fields(value, path + ".bool", "name", "equals");
                if (value["equals"]?.Type != JTokenType.Boolean)
                {
                    Issue(path + ".bool.equals", "需要布尔值");
                    return default;
                }
                return ReadSignal(value["name"], path + ".bool.name", (bool)value["equals"]);
            }
            Issue(path, "前置条件只支持 UI、状态、bool 和 trigger");
            return default;
        }

        // 信号可以在运行后才首次出现，编译时只检查名称和预期类型。
        private LogRule ReadSignal(JToken token, string path, bool? expected)
        {
            string name = Text(token, path, 80);
            if (name == null)
                return default;
            if (!Signals.IsValidName(name))
            {
                Issue(path, "信号名须以英文字母开头，仅允许英文字母、数字、点、下划线和短横线");
                return default;
            }
            return new LogRule(null, 0, signal: new SignalRule(name, expected));
        }

        // 校验别名、注册类型和受支持字段，生成同帧取样谓词。
        private LogRule ReadSample(JObject rule, string kind, string path)
        {
            Fields(rule, path, kind);
            path += "." + kind;
            JObject sample = ObjectValue(rule[kind], path);
            string id = Text(sample["target"], path + ".target", 80);
            TaskTargets.Entry target = id == null ? null : TaskTargets.Find(id);
            if (target == null || target.Kind != kind)
            {
                Issue(path + ".target", "目标未登记为 " + kind + "，可通过 inspect 的 targets 查看候选");
                return default;
            }

            if (kind == "ui")
            {
                Fields(sample, path, "target", "active", "interactable", "text");
                var fields = new JObject();
                foreach (JProperty field in sample.Properties())
                {
                    if (field.Name == "target")
                        continue;
                    if (Array.IndexOf(new[] { "active", "interactable", "text" }, field.Name) < 0)
                        continue;

                    if (!target.Checks.Contains(field.Name))
                        Issue(path + "." + field.Name, "该目标未登记此检查");
                    bool valid = field.Name == "text" ?
                        field.Value.Type == JTokenType.String && ((string)field.Value).Length <= 512 :
                        field.Value.Type == JTokenType.Boolean;
                    if (!valid)
                        Issue(path + "." + field.Name, "检查值的类型或长度无效");
                    fields.Add(field.Name, field.Value.DeepClone());
                }
                if (!fields.HasValues)
                    Issue(path, "需要至少一项界面检查");
                return new LogRule(null, 0, new TaskSampleRule(target, fields));
            }

            Fields(sample, path, "target", "equals");
            JToken expected = sample["equals"];
            if (!StateValue(target.ValueType, expected))
            {
                Issue(path + ".equals", "预期值必须与注册的标量类型匹配且有限");
                return default;
            }

            return new LogRule(null, 0, new TaskSampleRule(target, expected));
        }

        // 用注册类型验证期望状态，允许数值比较但不转译字符串。
        private static bool StateValue(Type type, JToken value)
        {
            if (type == typeof(string))
                return value?.Type == JTokenType.String && ((string)value).Length <= 512;
            if (type == typeof(bool))
                return value?.Type == JTokenType.Boolean;
            if (value?.Type is not (JTokenType.Integer or JTokenType.Float))
                return false;
            if (!TaskSample.IsFinite((double)value))
                return false;
            if (type == typeof(float))
                return (double)value >= -float.MaxValue && (double)value <= float.MaxValue;
            if (type == typeof(int) || type == typeof(long))
                return decimal.TryParse(value.ToString(Newtonsoft.Json.Formatting.None),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                    out decimal number) && number >= long.MinValue && number <= long.MaxValue;
            return true;
        }

        // 编译叶子日志判据，sequence 与 failOn 禁止 count。
        private LogRule ReadEvent(JToken token, string path, bool allowCount)
        {
            JObject rule = ObjectValue(token, path);
            if (allowCount)
                Fields(rule, path, "log", "count");
            else
                Fields(rule, path, "log");
            int count = allowCount && rule["count"] != null ?
                Integer(rule["count"], path + ".count", 1, 10000) : 1;
            return new LogRule(ReadFilter(rule["log"], path + ".log"), count);
        }

        // 将 JSON 过滤器转换成仅捕获标量和枚举数组的谓词。
        private Predicate<LoggerSnapshot> ReadFilter(JToken token, string path)
        {
            JObject filter = ObjectValue(token, path);
            Fields(filter, path, FilterFields);
            if (!filter.HasValues)
                Issue(path, "过滤器不能为空");
            if (filter["messageEquals"] != null && filter["messageContains"] != null)
                Issue(path + ".messageContains", "与 messageEquals 互斥");
            LogType[] types = ReadTypes(filter["types"], path + ".types");
            string tag = OptionalText(filter, "tag", path, 128);
            string file = OptionalText(filter, "file", path, 256);
            string method = OptionalText(filter, "method", path, 128);
            string block = OptionalText(filter, "block", path, 128);
            string equals = OptionalText(filter, "messageEquals", path, 1024);
            string contains = OptionalText(filter, "messageContains", path, 1024);
            // 所有已指定字段都匹配时才计入，正文包含条件使用完整消息。
            return row => (types == null || Array.IndexOf(types, row.LogType) >= 0)
                && (tag == null || string.Equals(tag, row.Tag, StringComparison.Ordinal))
                && (file == null || string.Equals(file, row.Source.FileName, StringComparison.Ordinal))
                && (method == null || string.Equals(method, row.Source.MethodName, StringComparison.Ordinal))
                && (block == null || string.Equals(block, row.Source.BlockId, StringComparison.Ordinal))
                && (equals == null || string.Equals(equals, row.Message, StringComparison.Ordinal))
                && (contains == null || (row.Message ?? "").IndexOf(contains, StringComparison.Ordinal) >= 0);
        }

        // 验证日志类型使用标准枚举名且不重复。
        private LogType[] ReadTypes(JToken token, string path)
        {
            if (token == null)
                return null;
            JArray values = ArrayValue(token, path, 1, 5);
            var types = new LogType[values.Count];
            for (int i = 0, count = values.Count; i < count; i++)
            {
                string itemPath = $"{path}[{i}]";
                string value = Text(values[i], itemPath, 16);
                if (!Enum.TryParse(value, out LogType type) || Enum.GetName(typeof(LogType), type) != value)
                    Issue(itemPath, "无效日志类型");
                else if (Array.IndexOf(types, type, 0, i) >= 0)
                    Issue(itemPath, "日志类型重复");
                types[i] = type;
            }

            return types;
        }

        // 拒绝对象上的未知字段。
        private void Fields(JObject value, string path, params string[] names)
        {
            foreach (JProperty property in value.Properties())
            {
                if (Array.IndexOf(names, property.Name) < 0)
                    Issue(path.Length == 0 ? property.Name : path + "." + property.Name, "未知字段");
            }
        }

        // 检查对象类型，错误时提供空对象供后续校验。
        private JObject ObjectValue(JToken value, string path)
        {
            if (value is JObject obj)
                return obj;
            Issue(path, "需要对象");
            return new JObject();
        }

        // 检查数组形状并限制错误输入的后续处理量。
        private JArray ArrayValue(JToken value, string path, int min, int max)
        {
            if (value is JArray array && array.Count >= min && array.Count <= max)
                return array;
            Issue(path, $"需要 {min}～{max} 项的数组");
            return new JArray();
        }

        // 读取可选非空字符串。
        private string OptionalText(JObject value, string field, string path, int max) =>
            value[field] == null ? null : Text(value[field], path + "." + field, max);

        // 验证非空字符串及其长度。
        private string Text(JToken value, string path, int max)
        {
            string result = value?.Type == JTokenType.String ? (string)value : null;
            if (!string.IsNullOrWhiteSpace(result) && result.Length <= max)
                return result;
            Issue(path, $"需要长度不超过 {max} 的非空字符串");
            return null;
        }

        // 读取有界整数，拒绝隐式字符串转换与溢出。
        private int Integer(JToken value, string path, int min, int max)
        {
            if (value?.Type == JTokenType.Integer && int.TryParse(value.ToString(), out int result)
                && result >= min && result <= max)
                return result;
            Issue(path, $"需要 {min}～{max} 的整数");
            return min;
        }

        // 只接受有限且位于单位区间的归一化坐标。
        private float Coordinate(JToken value, string path)
        {
            if (value?.Type == JTokenType.Integer || value?.Type == JTokenType.Float)
            {
                double number = (double)value;
                if (number >= 0 && number <= 1)
                    return (float)number;
            }
            Issue(path, "坐标必须在 0～1 内");
            return 0;
        }

        // 添加一条可用于工具与窗口独立呈现的诊断。
        private void Issue(string path, string message, string code = "INVALID_ARGUMENT") =>
            _issues.Add(new JObject { ["path"] = path, ["message"] = message, ["code"] = code });
}
}
