using System;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TControl;
using UnityEditor;
using UnityEditorInternal;
using DebugLog = TDebug.TDebug;

namespace TQA.Editor
{
    internal sealed class TaskService
    {
        // 项目本机的定义与报告存档。
        private readonly TaskStore _store;
        // 每个服务实例使用独立的请求账本。
        private readonly RequestLedger _requests = new RequestLedger();
        // 唯一的活动运行，待报告成功写入后释放。
        private TaskRunner _active;

        // 成功写入或开始运行后通知窗口按需刷新目录，避免每帧读取全部文件。
        internal int CatalogVersion { get; private set; }

        // 建立与监听实例相同寿命的调度服务。
        internal TaskService(string root)
        {
            _store = new TaskStore(root);
            _store.Recover();
        }

        // 只读任务查询与经过授权的变更共享同一个主线程入口。
        internal JObject Execute(string name, JObject args)
        {
            switch (name)
            {
                case "tqa_task_inspect":
                    return Inspect(args);
                case "tqa_task_validate":
                    return Validate(args);
                case "tqa_task_get":
                    return Get(args);
            }

            if (!TQAServer.Control)
                throw new TQAFault("CONTROL_DISABLED", "请在 TQA 窗口开启控制权限", 403);
            return _requests.Execute(name, (string)args["requestId"], args, () =>
            {
                return name switch
                {
                    "tqa_task_create" => Create(args),
                    "tqa_task_run" => Start(args),
                    "tqa_task_cancel" => Cancel((string)args["runId"]),
                    _ => throw new TQAFault("UNKNOWN_TOOL", "请重新读取 /skills", 404)
                };
            }, runId => _active?.Id == runId || _store.HasRun(runId));
        }

        // 推进运行并独立完成持久化，客户端轮询不参与调度。
        internal void Tick()
        {
            if (_active == null)
                return;
            _active.Tick(EditorApplication.timeSinceStartup);
            PersistFinished();
        }

        // 当前运行编号，窗口轮询无需重复枚举已落盘历史。
        internal string ActiveRunId => _active?.Finished == false ? _active.Id : null;

        // 撤权或退出时立即执行清理并写入中断报告。
        internal void Interrupt(string reason)
        {
            if (_active == null)
                return;
            _active.Finish("Inconclusive", reason, EditorApplication.timeSinceStartup);
            PersistFinished();
        }

        // 在终态落盘后再释放运行槽和清理旧记录。
        private void PersistFinished()
        {
            if (_active?.Finished != true)
                return;
            try
            {
                JObject report = _active.Snapshot();
                if (Encoding.UTF8.GetByteCount(report.ToString(Formatting.None)) > 512 * 1024)
                    TrimReport(report);
                _store.FinishRun(_active.Id, report);
                _active = null;
                CatalogVersion++;
                _store.Prune();
            }
            catch (Exception error)
            {
                TQAServer.Notice = "任务报告存储失败 " + error.GetType().Name;
            }
        }

        // 超预算时保留证据索引和帧号，清除冗余文本。
        private static void TrimReport(JObject report)
        {
            report["evidenceTruncated"] = true;
            foreach (JObject step in report["steps"])
            {
                foreach (JObject row in step["evidence"])
                {
                    row.Remove("message");
                    row.Remove("tag");
                    row.Remove("file");
                    row["truncated"] = true;
                }
            }
        }

        // 使用同一个入口输出能力和历史列表。
        private JObject Inspect(JObject args)
        {
            string section = (string)args["section"] ?? "capabilities";
            if (section == "capabilities")
            {
                JArray blockers = Blockers(false);
                JArray inputBlockers = Blockers(true);
                return new JObject
                {
                    ["version"] = 1,
                    ["actions"] = new JArray(TaskCatalog.Actions),
                    ["conditions"] = new JArray("log", "count", "sequence", "all", "any", "noLog", "ui", "state", "before", "bool", "trigger"),
                    ["limits"] = new JObject
                    {
                        ["steps"] = 64, ["timeoutMs"] = 300000, ["logsPerTick"] = 256,
                        ["frozenClipBytes"] = 1024 * 1024
                    },
                    ["ready"] = blockers.Count == 0, ["blockers"] = blockers,
                    ["inputReady"] = inputBlockers.Count == 0, ["inputBlockers"] = inputBlockers
                };
            }

            if (section == "schema")
                return new JObject { ["schema"] = TaskCatalog.Snapshot() };
            if (section == "environment")
                return EnvironmentSnapshot();

            JObject[] rows = section switch
            {
                "tasks" => _store.ListTasks(),
                "runs" => ListRuns(),
                "targets" => TaskTargets.Inspect(),
                "signals" => InspectSignals(),
                "examples" => TaskCatalog.Templates(),
                _ => throw new TQAFault("INVALID_ARGUMENT", "section 无效")
            };
            int offset = (int?)args["offset"] ?? 0;
            int limit = (int?)args["limit"] ?? 20;
            var page = new JArray(rows.Skip(offset).Take(limit));
            long next = (long)offset + page.Count;
            return new JObject { ["items"] = page, ["nextOffset"] = next < rows.Length ? new JValue(next) : JValue.CreateNull() };
        }

        // 信号监视只复制数据，不注册新名称，也不改变待消费状态。
        internal static JObject[] InspectSignals() => Signals.All
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .Select(entry => new JObject
            {
                ["name"] = entry.Name, ["type"] = entry.IsTrigger ? "trigger" : "bool",
                [entry.IsTrigger ? "pending" : "value"] = entry.Value,
                ["lastFrame"] = entry.Frame, ["consumedFrame"] = entry.ConsumedFrame
            })
            .ToArray();

        // 当前运行优先，其他运行来自可重载的终态存储。
        private JObject[] ListRuns()
        {
            JObject[] rows = _store.ListRuns();
            if (_active == null)
                return rows;
            JObject active = _active.Snapshot();
            var current = new JObject
            {
                ["runId"] = _active.Id, ["taskId"] = active["taskId"].DeepClone(), ["status"] = _active.Status,
                ["name"] = active["name"]?.DeepClone(), ["revision"] = active["revision"].DeepClone(),
                ["saved"] = active["saved"].DeepClone()
            };
            return rows.Prepend(current).ToArray();
        }

        // 校验结构及当前环境，不保存定义或取得租约。
        private JObject Validate(JObject args)
        {
            JObject saved = ReadDefinition(args, out JObject spec);
            TaskCompilation compiled = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            JArray issues = compiled.Issues;
            var blockers = new JArray();
            if (compiled.Plan != null)
            {
                blockers = Blockers(compiled.Plan);
                try
                {
                    JObject clips = saved == null ? TaskClips.Freeze(compiled.Plan) : (JObject)saved["frozenClips"];
                    // 校验与保存统一限制所有冻结片段之和，不能逐段合格就声称可运行。
                    if (Encoding.UTF8.GetByteCount(clips.ToString(Formatting.None)) > 1024 * 1024)
                        throw new TQAFault("TOO_LARGE", "冻结片段合计超过 1 MiB", 413);
                    TaskClips.Prepare(compiled.Plan, clips);
                }
                catch (TQAFault fault)
                {
                    if (fault.Code == "WINDOW_CLOSED")
                        AddBlocker(blockers, fault.Code);
                    else
                        issues.Add(new JObject { ["code"] = fault.Code, ["path"] = "steps", ["message"] = fault.Message });
                }
            }

            return new JObject
            {
                ["valid"] = issues.Count == 0, ["runnable"] = issues.Count == 0 && blockers.Count == 0,
                ["issues"] = issues, ["blockers"] = blockers
            };
        }

        // 保存完整定义和当时的片段副本。
        private JObject Create(JObject args)
        {
            var spec = (JObject)args["spec"];
            TaskPlan plan = RequirePlan(spec);
            string id = (string)args["taskId"];
            int? baseRevision = (int?)args["baseRevision"];
            JObject saved = _store.SaveRevision(spec, TaskClips.Freeze(plan), id, baseRevision);
            CatalogVersion++;
            return new JObject
            {
                ["taskId"] = saved["taskId"].DeepClone(), ["revision"] = saved["revision"].DeepClone(),
                ["name"] = plan.Name, ["saved"] = true
            };
        }

        // 接受请求并落盘运行标记，实际输入由之后的 Tick 投递。
        private JObject Start(JObject args)
        {
            double started = EditorApplication.timeSinceStartup;
            if (_active != null)
                throw new TQAFault("BUSY", "已有任务待结算", 409);
            JObject definition = ReadDefinition(args, out JObject spec);
            TaskPlan plan = RequirePlan(spec);
            JArray blockers = Blockers(plan);
            if (blockers.Count != 0)
                throw new TQAFault((string)blockers[0], "当前环境无法启动任务", 409);

            definition ??= TaskStore.Temporary(spec, TaskClips.Freeze(plan));
            Clip[] clips = TaskClips.Prepare(plan, (JObject)definition["frozenClips"]);
            string id = Guid.NewGuid().ToString("N");
            var runner = new TaskRunner(id, definition, plan, clips, started);
            _store.BeginRun(id, runner.Snapshot(), definition);
            Signals.BeginRun();
            _active = runner;
            CatalogVersion++;
            return new JObject
            {
                ["runId"] = id, ["taskId"] = definition["taskId"].DeepClone(),
                ["revision"] = definition["revision"].DeepClone(), ["status"] = runner.Status,
                ["saved"] = definition["saved"].DeepClone()
            };
        }

        // 按精确运行编号取消，历史报告保持原结论。
        private JObject Cancel(string id)
        {
            if (_active?.Id == id)
            {
                _active.Finish("Canceled", "CANCELED", EditorApplication.timeSinceStartup);
                JObject finished = _active.Snapshot();
                PersistFinished();
                return CancellationReceipt(finished);
            }

            return CancellationReceipt(_store.LoadRun(id));
        }

        // 取消回执保留目标运行及其清理结果。
        private static JObject CancellationReceipt(JObject report) => new JObject
        {
            ["runId"] = report["runId"].DeepClone(), ["status"] = report["status"].DeepClone(),
            ["cleanup"] = report["cleanup"].DeepClone()
        };

        // 查询运行快照或定义，不返回原始冻结输入内容。
        private JObject Get(JObject args)
        {
            string run = (string)args["runId"];
            string request = (string)args["requestId"];
            string task = (string)args["taskId"];
            int? revision = (int?)args["revision"];
            if ((run != null ? 1 : 0) + (request != null ? 1 : 0) + (task != null || revision != null ? 1 : 0) != 1)
                throw new TQAFault("INVALID_ARGUMENT", "提供且只提供一种查询标识");
            if (task != null || revision != null)
            {
                JObject definition = ExactRevision(task, revision);
                var clips = (JObject)definition["frozenClips"];
                definition.Remove("frozenClips");
                definition["clipSummary"] = new JObject { ["count"] = clips.Count };
                return definition;
            }

            if (request != null)
                run = _requests.FindRun(request) ??
                    throw new TQAFault("RUN_NOT_FOUND", "当前实例没有对应的启动请求", 404);
            if (_active?.Id == run)
                return _active.Snapshot();
            if (request != null && !_store.HasRun(run))
                throw new TQAFault("RESULT_EXPIRED", "运行报告已过期", 410);
            return _store.LoadRun(run);
        }

        // 任务页只取本轮定义中的条件，不暴露冻结输入数据。
        internal JArray RunSteps(string id) => _store.RunSteps(id);

        // 读取任务定义的两种合法输入。
        private JObject ReadDefinition(JObject args, out JObject spec)
        {
            spec = args["spec"] as JObject;
            string task = (string)args["taskId"];
            int? revision = (int?)args["revision"];
            if (spec != null)
            {
                if (task != null || revision != null)
                    throw new TQAFault("INVALID_ARGUMENT", "spec 与任务修订必须二选一");
                return null;
            }

            JObject saved = ExactRevision(task, revision);
            spec = (JObject)saved["spec"];
            return saved;
        }

        // 修订选择器同时要求任务标识和正整数版本。
        private JObject ExactRevision(string taskId, int? revision)
        {
            if (taskId == null || revision == null)
                throw new TQAFault("INVALID_ARGUMENT", "需要 taskId 和 revision");
            return _store.LoadRevision(taskId, revision.Value);
        }

        // 写请求在结束整份静态校验后才允许继续。
        private static TaskPlan RequirePlan(JObject spec)
        {
            TaskCompilation compiled = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            if (compiled.Plan != null)
                return compiled.Plan;
            JToken issue = compiled.Issues[0];
            throw new TQAFault((string)issue["code"], $"{issue["path"]} {issue["message"]}");
        }

        // 分别报告纯观察和需要输入的运行条件，窗口关闭不影响纯观察。
        private JObject EnvironmentSnapshot()
        {
            TControlWindow window = TControlWindow.Current;
            JArray blockers = Blockers(false);
            JArray inputBlockers = Blockers(true);
            return new JObject
            {
                ["playing"] = EditorApplication.isPlaying, ["paused"] = EditorApplication.isPaused,
                ["focused"] = InternalEditorUtility.isApplicationActive, ["control"] = TQAServer.Control,
                ["logReady"] = DebugLog.Enabled && DebugLog.CaptureMinLevel <= DebugLog.DefaultLevel &&
                    DebugLog.PendingCount == 0,
                ["pendingLogs"] = DebugLog.PendingCount, ["windowOpen"] = window != null,
                ["inputBusy"] = InputBusy(window), ["taskBusy"] = _active != null,
                ["ready"] = blockers.Count == 0, ["blockers"] = blockers,
                ["inputReady"] = inputBlockers.Count == 0, ["inputBlockers"] = inputBlockers
            };
        }

        // 只有实际投递输入的步骤需要独占工作区。
        private JArray Blockers(TaskPlan plan) =>
            Blockers(plan.Steps.Any(step => step.Action.Kind != TaskActionKind.Observe));

        // 外部控制、正在回放或录制都会占用同一工作区。
        private static bool InputBusy(TControlWindow window) =>
            window != null && (window.ExternalInput || window.InputDriver.Active || window.Phone.Recording);

        // 返回只读的准备状态，不主动提升采集阈值或授权。
        private JArray Blockers(bool hasInput)
        {
            var blockers = new JArray();
            if (!TQAServer.Control)
                AddBlocker(blockers, "CONTROL_DISABLED");
            if (_active != null)
                AddBlocker(blockers, "BUSY");
            if (!EditorApplication.isPlaying || EditorApplication.isPaused || !InternalEditorUtility.isApplicationActive)
                AddBlocker(blockers, "PLAY_SESSION_UNAVAILABLE");
            if (!DebugLog.Enabled || DebugLog.CaptureMinLevel > DebugLog.DefaultLevel)
                AddBlocker(blockers, "CAPTURE_UNAVAILABLE");
            if (DebugLog.PendingCount != 0)
                AddBlocker(blockers, "PENDING_LOGS");
            if (hasInput)
            {
                var window = TControlWindow.Current;
                if (window == null)
                    AddBlocker(blockers, "WINDOW_CLOSED");
                else if (InputBusy(window))
                    AddBlocker(blockers, "BUSY");
            }
            return blockers;
        }

        // 对同一环境原因只输出一条阻碍。
        private static void AddBlocker(JArray blockers, string code)
        {
            if (!blockers.Any(item => (string)item == code))
                blockers.Add(code);
        }
    }
}
