using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TQA.Editor
{
    internal sealed class RequestLedger
    {
        // 每个服务实例可接收的非取消写操作数。
        internal const int Capacity = 4096;
        // 实例内回执索引，租约释放不会清除此表。
        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        // 已占用的非取消回执数。
        private int _accepted;

        private sealed class Entry
        {
            // 工具名独立保存，用于按启动请求查历史。
            internal string Tool { get; }
            // 规范化参数的定长摘要，避免回执表保留大型任务定义。
            internal string Fingerprint { get; }
            // 首次完成接收后的不可变回执文本。
            internal string Receipt { get; }
            // 运行回执关联的持久化报告编号。
            internal string RunId { get; }

            // 保存首次接收结果。
            internal Entry(string tool, string fingerprint, JObject receipt)
            {
                Tool = tool;
                Fingerprint = fingerprint;
                Receipt = receipt.ToString(Formatting.None);
                RunId = (string)receipt["runId"];
            }
        }

        // 在检查当前片段、忙碌或版本前查重，先前接受的请求始终返回原回执。
        internal JObject Execute(string name, string requestId, JObject args,
            Func<JObject> accept, Func<string, bool> runAvailable)
        {
            if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128)
                throw new TQAFault("INVALID_ARGUMENT", "requestId 长度必须为 1～128");

            string fingerprint = Fingerprint(args);
            if (_entries.TryGetValue(requestId, out Entry previous))
            {
                if (previous.Tool != name || previous.Fingerprint != fingerprint)
                    throw new TQAFault("REQUEST_CONFLICT", "requestId 已用于不同请求", 409);
                if (previous.RunId != null && !runAvailable(previous.RunId))
                    throw new TQAFault("RESULT_EXPIRED", "运行报告已过期", 410);
                return JObject.Parse(previous.Receipt, new JsonLoadSettings());
            }

            bool cancel = name == "tqa_task_cancel";
            if (!cancel && _accepted >= Capacity)
                throw new TQAFault("BUSY", "本实例的任务写请求回执已达到上限", 409);

            JObject receipt = accept();
            _entries.Add(requestId, new Entry(name, fingerprint, receipt));
            if (!cancel)
                _accepted++;
            return receipt;
        }

        // 通过启动请求的原始编号查找运行，其他写操作没有查询关联。
        internal string FindRun(string requestId)
        {
            if (!_entries.TryGetValue(requestId, out Entry entry))
                return null;
            if (entry.Tool != "tqa_task_run")
                return null;
            return entry.RunId;
        }

        // 为规范化 JSON 计算定长摘要，字符串、整数与浮点值原样编码。
        private static string Fingerprint(JObject args)
        {
            using var hash = SHA256.Create();
            string canonical = Canonicalize(args).ToString(Formatting.None);
            return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(canonical)));
        }

        // 递归按 Ordinal 排列对象属性，保持数组顺序和标量类型。
        private static JToken Canonicalize(JToken token)
        {
            if (token is JObject obj)
            {
                var result = new JObject();
                foreach (JProperty property in obj.Properties().OrderBy(property => property.Name, StringComparer.Ordinal))
                    result.Add(property.Name, Canonicalize(property.Value));
                return result;
            }

            if (token is JArray array)
            {
                var result = new JArray();
                foreach (JToken item in array)
                    result.Add(Canonicalize(item));
                return result;
            }

            return token.DeepClone();
        }
    }
}
