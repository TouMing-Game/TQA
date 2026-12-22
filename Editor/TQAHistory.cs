using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TDebug;
using UnityEngine;
using DebugLog = TDebug.TDebug;

namespace TQA.Editor
{
    /// <summary>在主线程冻结有界历史，剔除 Unity 对象后交给后台查询。</summary>
    internal sealed class TQAHistory
    {
        /// <summary>查询开始时的历史代次。</summary>
        private readonly string _generation = DebugLog.HistoryGeneration;
        /// <summary>冻结时的最后写入序号。</summary>
        private readonly long _last = DebugLog.HistoryWritten;
        /// <summary>按时间递增的纯数据快照。</summary>
        private readonly LoggerSnapshot[] _rows = new LoggerSnapshot[DebugLog.HistoryCount];
        /// <summary>最早仍可读取的序号。</summary>
        private long First => _last - _rows.Length + 1;

        /// <summary>同一次主线程调用内复制，不触发提交或刷新窗口。</summary>
        internal TQAHistory()
        {
            for (int i = 0, count = _rows.Length; i < count; i++)
            {
                LoggerSnapshot log = DebugLog.GetHistory(i);
                _rows[i] = new LoggerSnapshot(log.Message, log.LogType, log.Level, log.Tag, null,
                    log.Frame, log.Time, log.Source);
            }
        }

        /// <summary>路由后台查询。</summary>
        internal JObject Read(string name, JObject args)
        {
            if (name == "tdebug_detail")
                return Detail(args);
            if (name == "tdebug_summary")
                return Summary(args);
            return Query(args);
        }

        /// <summary>构造可跨请求使用的历史位置。</summary>
        private string Id(long sequence) => _generation + ":" + sequence;

        /// <summary>验证位置所属的历史代次和数值范围。</summary>
        private long Position(string id)
        {
            string[] parts = id.Split(':');
            if (parts.Length != 2)
                throw InvalidCursor();
            if (parts[0] != _generation)
                throw new TQAFault("HISTORY_RESET", "历史已重置，请重新读取 status", 409);
            if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long value))
                throw InvalidCursor();
            if (value > _last)
                throw InvalidCursor();
            return value;
        }

        /// <summary>生成统一位置错误。</summary>
        private static TQAFault InvalidCursor() => new TQAFault("INVALID_CURSOR", "检查游标、方向和筛选条件");

        /// <summary>文件只显示项目内相对位置或文件名。</summary>
        private static string FileName(LoggerSourceInfo source)
        {
            string path = (source.FilePath ?? "").Replace('\\', '/');
            string root = TQAServer.Root;
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return path.Substring(root.Length);
            if (path.StartsWith("Assets/", StringComparison.Ordinal))
                return path;
            return source.FileName ?? "";
        }

        /// <summary>判断字段是否包含指定文字。</summary>
        private static bool Contains(string value, string text)
        {
            return (value ?? "").IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>按各独立筛选条件取交集。</summary>
        private static bool Match(LoggerSnapshot row, JObject args)
        {
            if (row.Level < args.Value<int?>("minLevel"))
                return false;
            if (row.Frame < args.Value<int?>("frameFrom"))
                return false;
            if (row.Frame > args.Value<int?>("frameTo"))
                return false;
            if (args["types"] is JArray types && !types.Any(type => (string)type == row.LogType.ToString()))
                return false;
            if (args["tag"] != null && (string)args["tag"] != row.Tag)
                return false;
            LoggerSourceInfo source = row.Source;
            if (args["file"] != null && !Contains(FileName(source), (string)args["file"]))
                return false;
            if (args["method"] != null && !Contains(source.MethodName, (string)args["method"]))
                return false;
            if (args["block"] != null && !Contains(source.BlockId, (string)args["block"]))
                return false;
            string text = (string)args["text"];
            return string.IsNullOrEmpty(text) || Contains(row.Message, text) || Contains(FileName(source), text)
                || Contains(source.MethodName, text) || Contains(source.BlockId, text)
                || Contains(source.NamespaceName, text) || Contains(source.TypeName, text);
        }

        /// <summary>限制超长字段并避免截断代理对。</summary>
        private static string Clip(string text, int length = 160)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            if (text.Length <= length)
                return text;
            if (char.IsHighSurrogate(text[length - 1]))
                length--;
            return text.Substring(0, length);
        }

        /// <summary>构建单条摘要或带续读位置的详情。</summary>
        private JObject Item(long sequence, int offset = 0, bool detail = false)
        {
            LoggerSnapshot row = _rows[sequence - First];
            if (offset > row.Message.Length)
                throw new TQAFault("INVALID_ARGUMENT", "offset 超出消息长度");
            if (offset < row.Message.Length && char.IsLowSurrogate(row.Message[offset]))
                throw new TQAFault("INVALID_ARGUMENT", "请使用返回的 nextOffset");
            int length = Math.Min(row.Message.Length - offset, detail ? 8192 : 240);
            if (length > 0 && char.IsHighSurrogate(row.Message[offset + length - 1]))
                length--;
            string message = row.Message.Substring(offset, length);
            int end = offset + message.Length;
            var item = new JObject
            {
                ["id"] = Id(sequence),
                ["frame"] = row.Frame,
                ["time"] = row.Time,
                ["type"] = row.LogType.ToString(),
                ["level"] = row.Level,
                ["tag"] = Clip(row.Tag),
                ["message"] = message,
                ["file"] = Clip(FileName(row.Source), 320),
                ["line"] = row.Source.LineNumber,
                ["method"] = Clip(row.Source.MethodName),
                ["truncated"] = end < row.Message.Length
            };
            if (detail)
            {
                item["namespace"] = Clip(row.Source.NamespaceName);
                item["class"] = Clip(row.Source.TypeName);
                item["block"] = Clip(row.Source.BlockId);
                item["nextOffset"] = end < row.Message.Length ? (int?)end : null;
            }
            return item;
        }

        /// <summary>详情以未过滤的时间线为上下文。</summary>
        private JObject Detail(JObject args)
        {
            long sequence = Position((string)args["id"]);
            if (sequence < First)
                throw new TQAFault("LOG_EXPIRED", "记录已被覆盖", 410);
            var nearby = new JArray();
            long start = Math.Max(First, sequence - (args.Value<int?>("before") ?? 3));
            long end = Math.Min(_last, sequence + (args.Value<int?>("afterCount") ?? 3));
            int bytes = 0;
            for (long i = start; i <= end; i++)
            {
                if (i == sequence)
                    continue;
                JObject item = Item(i);
                bytes += Size(item);
                if (bytes > 65000)
                    break;
                nearby.Add(item);
            }
            return new JObject
            {
                ["source"] = "runtime",
                ["item"] = Item(sequence, args.Value<int>("offset"), true),
                ["context"] = nearby,
                ["contextTruncated"] = nearby.Count < end - start
            };
        }

        /// <summary>计算紧凑 JSON 大小。</summary>
        private static int Size(JObject item) => Encoding.UTF8.GetByteCount(item.ToString(Formatting.None));

        /// <summary>游标固定筛选条件，允许翻页时改变页大小。</summary>
        private static string FilterKey(JObject args)
        {
            var filter = new JObject();
            var fields = args
                .Properties()
                .OrderBy(p => p.Name, StringComparer.Ordinal);
            foreach (JProperty field in fields)
            {
                if (field.Name is "cursor" or "after" or "limit" or "order")
                    continue;
                filter[field.Name] = field.Value;
            }
            using var hash = SHA256.Create();
            byte[] data = Encoding.UTF8.GetBytes(filter.ToString(Formatting.None));
            return Convert.ToBase64String(hash.ComputeHash(data));
        }

        /// <summary>锁定查询上下界，环形覆盖时报告尚未读到的区间。</summary>
        private JObject Query(JObject args)
        {
            string key = FilterKey(args);
            bool ascending = (string)args["order"] == "asc";
            long low = First;
            long high = _last;
            long tail = _last;
            if (args["after"] != null)
            {
                if (args["cursor"] != null)
                    throw InvalidCursor();
                if ((string)args["order"] == "desc")
                    throw InvalidCursor();
                low = Position((string)args["after"]) + 1;
                ascending = true;
            }
            if (args["cursor"] != null)
            {
                string[] parts = ((string)args["cursor"]).Split('|');
                if (parts.Length != 5)
                    throw InvalidCursor();
                if (parts[4] != key)
                    throw InvalidCursor();
                tail = Position(parts[0]);
                // 游标必须描述同一批数据的非空子区间，防止越界读取。
                if (!long.TryParse(parts[1], out low) || !long.TryParse(parts[2], out high)
                    || low < 1 || high < low || high > tail || parts[3] is not ("asc" or "desc"))
                    throw InvalidCursor();
                if (args["order"] != null && (string)args["order"] != parts[3])
                    throw InvalidCursor();
                ascending = parts[3] == "asc";
            }

            var items = new JArray();
            var result = new JObject
            {
                ["source"] = "runtime", ["items"] = items, ["tailCursor"] = Id(tail),
                ["gap"] = low < First && low <= high, ["nextCursor"] = null
            };
            if ((bool)result["gap"])
            {
                result["missingFrom"] = low;
                result["missingTo"] = Math.Min(high, First - 1);
                low = First;
            }
            int limit = args.Value<int?>("limit") ?? 30;
            int bytes = 0;
            while (low <= high)
            {
                long current = ascending ? low : high;
                if (Match(_rows[current - First], args))
                {
                    JObject item = Item(current);
                    bytes += Size(item);
                    // 留出信封和游标空间，未放入本页的记录仍包含在下一页区间中。
                    if (items.Count >= limit || bytes > 128000)
                    {
                        string direction = ascending ? "asc" : "desc";
                        result["nextCursor"] = $"{Id(tail)}|{low}|{high}|{direction}|{key}";
                        break;
                    }
                    items.Add(item);
                }
                if (ascending)
                    low++;
                else
                    high--;
            }
            return result;
        }

        /// <summary>使用完整字段分组，仅在输出时截断组名。</summary>
        private static string GroupKey(LoggerSnapshot row, string field)
        {
            return field switch
            {
                "tag" => row.Tag,
                "message" => row.Message,
                "source" => $"{FileName(row.Source)}:{row.Source.LineNumber} {row.Source.MethodName}",
                _ => row.LogType.ToString()
            };
        }

        /// <summary>统计所有匹配记录，按组大小降序输出。</summary>
        private JObject Summary(JObject args)
        {
            var groups = new JArray();
            int total = 0;
            int limit = args.Value<int?>("limit") ?? 10;
            string field = (string)args["groupBy"] ?? "type";
            var matches = Enumerable
                .Range(0, _rows.Length)
                .Where(i => Match(_rows[i], args))
                .GroupBy(i => GroupKey(_rows[i], field))
                .OrderByDescending(group => group.Count());
            foreach (var group in matches)
            {
                int count = group.Count();
                total += count;
                if (groups.Count >= limit)
                    continue;
                groups.Add(new JObject
                {
                    ["key"] = Clip(group.Key), ["count"] = count,
                    ["firstId"] = Id(First + group.First()), ["lastId"] = Id(First + group.Last())
                });
            }
            return new JObject
            {
                ["source"] = "runtime", ["total"] = total, ["groupBy"] = field, ["groups"] = groups,
                ["tailCursor"] = Id(_last)
            };
        }
    }
}
