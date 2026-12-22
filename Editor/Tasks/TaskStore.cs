using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TQA.Editor
{
    internal sealed class TaskStore
    {
        // 活动标记和报告在同一受管理的运行目录中。
        private const string StartFile = "started.json";
        private const string ReportFile = "report.json";
        // 只保留最近完成的运行。
        private const int RunLimit = 100;
        // 本机定义的绝对目录。
        private readonly string _tasks;
        // 本机运行记录的绝对目录。
        private readonly string _runs;

        // 根据项目根目录定位两类记录。
        internal TaskStore(string root)
        {
            _tasks = Path.Combine(root, "UserSettings", "TQA", "Tasks");
            _runs = Path.Combine(root, "Library", "TQA", "Runs");
        }

        // 仅当基础版本仍为最新版本时追加，已存在的修订从不覆盖。
        internal JObject SaveRevision(JObject spec, JObject frozenClips, string taskId = null, int? baseRevision = null)
        {
            if ((taskId == null) != !baseRevision.HasValue)
                throw new TQAFault("INVALID_ARGUMENT", "taskId 和 baseRevision 必须成对提供");

            int revision = 1;
            if (taskId == null)
                taskId = Guid.NewGuid().ToString("N");
            else
            {
                string existing = DirectoryPath(_tasks, taskId, "taskId");
                int latest = LatestRevision(existing);
                if (latest == 0)
                    throw new TQAFault("TASK_NOT_FOUND", "任务不存在", 404);
                if (latest != baseRevision)
                    throw new TQAFault("STALE_REVISION", "任务已有更新的修订", 409);
                revision = checked(latest + 1);
            }

            JObject definition = Definition(taskId, revision, spec, frozenClips, true);
            Write(RevisionPath(taskId, revision), definition);
            return definition;
        }

        // 读取精确修订及冻结的片段数据。
        internal JObject LoadRevision(string taskId, int revision) =>
            Read(RevisionPath(taskId, revision), "TASK_NOT_FOUND", "任务修订不存在");

        // 建立尚未保存的临时定义，供一份运行记录独占使用。
        internal static JObject Temporary(JObject spec, JObject frozenClips) =>
            Definition(Guid.NewGuid().ToString("N"), 1, spec, frozenClips, false);

        // 输入前落盘快照，重载时只恢复证据，不重新执行。
        internal void BeginRun(string runId, JObject marker, JObject definition)
        {
            string directory = DirectoryPath(_runs, runId, "runId");
            Write(Path.Combine(directory, "definition.json"), definition);
            Write(Path.Combine(directory, StartFile), marker);
        }

        // 按运行编号读取当时的步骤，历史展示不能追随已更新的任务修订。
        internal JArray RunSteps(string runId)
        {
            string path = Path.Combine(DirectoryPath(_runs, runId, "runId"), "definition.json");
            if (!File.Exists(path))
                return null;
            JObject saved = Read(path, "RUN_NOT_FOUND", "找不到运行定义");
            return saved["spec"]?["steps"]?.DeepClone() as JArray;
        }

        // 原子发布不可变终态，读取时优先于开始标记。
        internal void FinishRun(string runId, JObject report)
        {
            string directory = DirectoryPath(_runs, runId, "runId");
            Write(Path.Combine(directory, ReportFile), report);
        }

        // 列出每个任务的最新修订摘要，分页由服务统一处理。
        internal JObject[] ListTasks() => OwnedDirectories(_tasks)
            .Select(path => new { Id = Path.GetFileName(path), Revision = LatestRevision(path) })
            .Where(item => item.Revision != 0)
            .OrderByDescending(item => File.GetLastWriteTimeUtc(RevisionPath(item.Id, item.Revision)))
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .Select(item => LoadRevision(item.Id, item.Revision))
            .Select(definition => new JObject
            {
                ["taskId"] = definition["taskId"].DeepClone(), ["revision"] = definition["revision"].DeepClone(),
                ["name"] = definition["spec"]["name"].DeepClone()
            })
            .ToArray();

        // 按终态持久化时间倒序遍历运行摘要。
        internal JObject[] ListRuns() => OwnedDirectories(_runs)
            .Select(directory => new FileInfo(Path.Combine(directory, ReportFile)))
            .Where(file => file.Exists)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenBy(file => file.DirectoryName, StringComparer.Ordinal)
            .Select(file => LoadRun(file.Directory.Name))
            .Select(report => new JObject
            {
                ["runId"] = report["runId"].DeepClone(), ["taskId"] = report["taskId"].DeepClone(),
                ["status"] = report["status"].DeepClone(),
                ["name"] = report["name"]?.DeepClone(), ["revision"] = report["revision"]?.DeepClone(),
                ["saved"] = report["saved"]?.DeepClone()
            })
            .ToArray();

        // 读取已落盘的终态报告。
        internal JObject LoadRun(string runId) => Read(
            Path.Combine(DirectoryPath(_runs, runId, "runId"), ReportFile),
            "RUN_NOT_FOUND", "终态报告不存在");

        // 检查终态报告是否仍保留。
        internal bool HasRun(string runId) =>
            File.Exists(Path.Combine(DirectoryPath(_runs, runId, "runId"), ReportFile));

        // 服务恢复时将过往开始标记归为中断，随后清理旧终态。
        internal void Recover()
        {
            foreach (string directory in OwnedDirectories(_runs))
            {
                string markerPath = Path.Combine(directory, StartFile);
                if (!File.Exists(markerPath))
                    continue;
                if (File.Exists(Path.Combine(directory, ReportFile)))
                    continue;

                string runId = Path.GetFileName(directory);
                JObject report = Read(markerPath, "RUN_NOT_FOUND", "运行标记不存在");
                report["status"] = "Inconclusive";
                report["reason"] = "INTERRUPTED";
                report["cleanup"] = new JObject
                {
                    ["inputReleased"] = JValue.CreateNull(),
                    ["leaseReleased"] = JValue.CreateNull(),
                    ["errors"] = new JArray("先前实例的清理状态无法确认")
                };
                FinishRun(runId, report);
            }

            Prune();
        }

        // 只清理自身生成且已完成的运行目录，跳过链接和未终结记录。
        internal void Prune()
        {
            var expired = OwnedDirectories(_runs)
                .Select(directory => new FileInfo(Path.Combine(directory, ReportFile)))
                .Where(file => file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ThenBy(file => file.DirectoryName, StringComparer.Ordinal)
                .Skip(RunLimit);

            foreach (FileInfo file in expired)
            {
                string directory = file.DirectoryName;
                foreach (string name in new[] { StartFile, "definition.json", ReportFile })
                    File.Delete(Path.Combine(directory, name));
                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                    Directory.Delete(directory);
            }
        }

        // 验证本机目录名符合插件分配的标识格式。
        private static string DirectoryPath(string root, string id, string label)
        {
            if (!IsId(id))
                throw new TQAFault("INVALID_ARGUMENT", label + " 无效");
            return Path.Combine(root, id);
        }

        // 排除大小写别名和路径特殊字符。
        private static bool IsId(string id) => Guid.TryParseExact(id, "N", out Guid value) &&
            string.Equals(id, value.ToString("N"), StringComparison.Ordinal);

        // 只枚举插件生成的目录，跳过目录链接。
        private static string[] OwnedDirectories(string root)
        {
            if (!Directory.Exists(root))
                return Array.Empty<string>();
            return Directory.EnumerateDirectories(root)
                .Where(path => IsId(Path.GetFileName(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                .ToArray();
        }

        // 校验修订号并组装内部路径。
        private string RevisionPath(string id, int revision)
        {
            if (revision < 1)
                throw new TQAFault("INVALID_ARGUMENT", "revision 必须为正整数");
            string file = revision.ToString(CultureInfo.InvariantCulture) + ".json";
            return Path.Combine(DirectoryPath(_tasks, id, "taskId"), file);
        }

        // 从现有不可变文件名定位最近版本。
        private static int LatestRevision(string directory)
        {
            if (!Directory.Exists(directory))
                return 0;
            int latest = 0;
            foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                    latest = Math.Max(value, latest);
            }
            return latest;
        }

        // 保持定义与调用方 JSON 独立，校验冻结片段的总字节预算。
        private static JObject Definition(string id, int revision, JObject spec, JObject clips, bool saved)
        {
            if (Encoding.UTF8.GetByteCount(clips.ToString(Formatting.None)) > 1024 * 1024)
                throw new TQAFault("TOO_LARGE", "冻结片段合计超过 1 MiB", 413);

            return new JObject
            {
                ["taskId"] = id, ["revision"] = revision, ["saved"] = saved,
                ["spec"] = spec.DeepClone(), ["frozenClips"] = clips.DeepClone()
            };
        }

        // 保留所有字符串类型，读取失败统一为存储错误。
        private static JObject Read(string path, string missingCode, string missingMessage)
        {
            try
            {
                using var stream = File.OpenText(path);
                using var reader = new JsonTextReader(stream) { DateParseHandling = DateParseHandling.None, MaxDepth = 16 };
                var result = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling =
                    DuplicatePropertyNameHandling.Error });
                if (reader.Read())
                    throw new JsonReaderException("文件包含额外内容");
                return result;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new TQAFault(missingCode, missingMessage, 404);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                throw new TQAFault("STORE_UNAVAILABLE", "任务文件读取失败", 503);
            }
        }

        // 先将完整 JSON 写入同目录临时文件，再原子发布新文件。
        private static void Write(string path, JObject value)
        {
            string directory = Path.GetDirectoryName(path);
            string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(temp, value.ToString(Formatting.None), new UTF8Encoding(false));
                File.Move(temp, path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new TQAFault("STORE_UNAVAILABLE", "任务文件写入失败", 503);
            }
            finally
            {
                try
                {
                    File.Delete(temp);
                }
                catch (IOException)
                {
                    // 临时文件写入或回收异常不能覆盖原始写入结果。
                }
                catch (UnauthorizedAccessException)
                {
                    // 临时文件后缀不会被识别为已保存修订。
                }
            }
        }
    }
}
