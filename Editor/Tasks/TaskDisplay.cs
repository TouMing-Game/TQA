using System;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.UIElements;

namespace TQA.Editor
{
    // 将 API 的原始记录转成紧凑的任务表和证据摘要。
    internal static class TaskDisplay
    {
        // 旧版和新版取消拼写共享状态。
        internal static string Status(string status) => status switch
        {
            "Running" => "运行中",
            "Passed" => "通过",
            "Failed" => "失败",
            "Inconclusive" => "证据不足",
            "Blocked" => "受阻",
            "Skipped" => "跳过",
            "Canceled" or "Cancelled" => "已取消",
            "Pending" => "等待",
            _ => "待运行"
        };

        // 复用列表元素的每次绑定都清除旧状态。
        internal static void Tint(Label label, string status)
        {
            label.EnableInClassList("pass", status == "Passed");
            label.EnableInClassList("fail", status == "Failed");
            label.EnableInClassList("blocked", status is "Inconclusive" or "Blocked");
            label.EnableInClassList("running", status == "Running");
            label.EnableInClassList("idle", status is "Skipped" or "Pending" or "Canceled" or "Cancelled" or null);
        }

        // 毫秒级显示短耗时，较长耗时换算成秒。
        internal static string Time(JToken elapsed)
        {
            if ((long?)elapsed is not long ms)
                return "—";
            return ms < 1000 ? $"{ms} ms" : $"{ms / 1000d:0.00} s";
        }

        // 表格只显示当前操作的主键或类型。
        internal static string Action(JToken action) => (string)action?["type"] switch
        {
            "press" => (string)(action["key"] ?? action["button"]),
            "playClip" => "回放",
            "tap" => "触摸",
            "observe" => "观察",
            _ => "—"
        };

        // 前置采样未通过时，必须对照前置条件，不能拿业务结果作比较。
        internal static bool WaitingBefore(JObject row)
        {
            if ((string)row["phase"] == "WaitingBefore")
                return true;
            return (string)row["status"] == "Blocked" && row["before"] != null && row["input"] == null;
        }

        // 输入时长来自定义，完成情况只取实际驱动结果。
        internal static string Input(JToken action, JToken receipt)
        {
            string name = Action(action);
            if (action?["type"]?.ToString() == "tap")
                name += $" ({action["x"]}, {action["y"]})";
            if ((string)action?["type"] is "tap" or "press")
                name += $" · {(int?)action["durationMs"] ?? 80} ms";
            if (receipt == null)
                return name;
            string result = (string)receipt["result"];
            if (result == "Completed" && (bool?)receipt["matched"] == true)
                result = "回读通过";
            return $"{name} · {result} · {receipt["appliedCount"]} 批";
        }

        // 同时显示可读原因和可搜索的原始错误码。
        internal static string Reason(string reason)
        {
            string label = reason switch
            {
                "EXPECTATION_TIMEOUT" => "等待条件超时",
                "OBSERVATION_TIMEOUT" => "观察时间不足",
                "PRECONDITION_TIMEOUT" => "前置条件超时",
                "FORBIDDEN_LOG" => "命中禁止日志",
                "CANCELED" => "已取消",
                "INPUT_INCOMPLETE" => "输入回执不完整",
                "LEASE_LOST" => "已失去控制权",
                _ => "运行中断"
            };
            return label + "    " + reason;
        }

        // 展开常用的状态、UI 与日志条件，原始数据仍可单独查看。
        internal static string Values(JToken token)
        {
            if (token == null)
                return "—";
            if (token is JArray list)
                return string.Join("\n", list.Select(Values));
            if (token is not JObject obj)
                return token.Type == JTokenType.String ? (string)token : token.ToString(Formatting.None);
            if (obj["reason"]?.Type == JTokenType.String)
                return (string)obj["reason"];
            if (obj["frame"] != null && obj["value"] != null)
                return Values(obj["value"]);
            if (obj["bool"] is JObject signal)
                return "bool:" + signal["name"] + " = " + Values(signal["equals"]);
            if (obj["trigger"] != null)
                return "trigger:" + obj["trigger"];
            if (obj["target"] != null)
            {
                if (obj["equals"] != null)
                    return obj["target"] + " = " + Values(obj["equals"]);
                var checks = obj.Properties().Where(p => p.Name != "target")
                    .Select(p => (string)obj["target"] + "." + p.Name + " = " + Values(p.Value));
                return string.Join("\n", checks);
            }
            if (obj["all"] != null)
                return Values(obj["all"]);
            if (obj["any"] != null)
                return "任一满足\n" + Values(obj["any"]);
            if (obj["sequence"] != null)
                return "依次出现\n" + Values(obj["sequence"]);
            if (obj["text"] != null && obj.Count == 1)
                return Values(obj["text"]);
            if (obj["log"] != null)
                return Values(obj["log"]) + (obj["count"] == null ? "" : $" × {obj["count"]}");
            if (obj["noLog"] != null)
                return "不得出现 " + Values(obj["noLog"]);
            if (obj["ui"] != null)
                return Values(obj["ui"]);
            if (obj["state"] != null)
                return Values(obj["state"]);
            var fields = obj
                .Properties()
                .Select(field => field.Name + " = " + Values(field.Value));
            return string.Join("\n", fields);
        }

        // 实测值带上字段名，与定义中的 UI 属性逐项对读。
        internal static string Actual(JToken samples)
        {
            if (samples is not JObject map)
                return Values(samples);
            return string.Join("\n", map.Properties().Select(ActualField));
        }

        // 保留缺失目标的原因，不把未取得的值显示为 false。
        private static string ActualField(JProperty sample)
        {
            if (sample.Value is JObject item && item["value"] is JObject ui)
            {
                return string.Join("\n", ui.Properties().Select(p => sample.Name + "." + p.Name + " = " + Values(p.Value)));
            }
            return sample.Name + " = " + Values(sample.Value);
        }

        // 优先显示首个反例，其他情况显示匹配条数和首条摘录。
        internal static string Evidence(JObject row, JToken forbidden)
        {
            if (row["status"] == null)
                return row["before"] == null ? $"限时    {Time(row["timeoutMs"])}" : "前置    " + Values(row["before"]);
            var matches = row["evidence"] as JArray;
            JToken evidence = forbidden ?? matches?.First;
            if (evidence == null)
                return row["actual"] == null ? "证据    暂无匹配的日志" : "证据    已记录目标采样，可在原始 JSON 查看帧号";
            string heading = forbidden == null ? $"命中 {matches.Count} 条" : "禁止日志";
            if (forbidden == null && (bool?)row["evidenceTruncated"] == true)
                heading = $"展示前 {matches.Count} 条";
            return $"{heading}    帧 {evidence["frame"]}   {evidence["file"]}   {evidence["message"]}";
        }
    }
}
