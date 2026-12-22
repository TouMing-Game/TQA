using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TControl;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace TQA.Editor
{
    internal sealed class TaskPanel
    {
        // 当前任务页的预置层级。
        private readonly VisualElement _page;
        // 任务与运行记录共用的分页列表。
        private readonly ListView _tasks;
        // 选中定义或运行的步骤表。
        private readonly ListView _steps;
        // 仅导入时显示的 JSON 输入框。
        private readonly TextField _spec;
        // 当前页的数据和对应修订号。
        private readonly List<JObject> _items = new();
        // 当前步骤的运行状态或定义。
        private readonly List<JObject> _rows = new();
        // 正在查看的定义摘要或运行摘要。
        private JObject _selected;
        // 可复制的完整报告，查看定义时为空。
        private JObject _report;
        // 运行或定义中的原始步骤，供核对预期和操作参数。
        private JArray _definitions;
        // 窗口已知的活动运行编号，停止操作仅针对此编号。
        private string _activeRun;
        // 当前显示的服务实例，切换后不能沿用旧选择。
        private string _instance;
        // 上次读取的目录版本，避免空闲时重复扫描磁盘。
        private int _version = -1;
        // 已保存任务与历史之间的分页状态。
        private int _offset;
        // 单页任务条数。
        private const int PageSize = 20;
        // 是否查看历史报告。
        private bool _history;
        // 是否正在导入，切页时保留未保存文本。
        private bool _editing;
        // 查看当前步骤的原始快照。
        private bool _raw;

        // 绑定静态 UXML。所有业务命令与 HTTP 共享参数校验、权限和运行服务。
        internal TaskPanel(VisualElement root)
        {
            _page = root.Q("tasks-page");
            _tasks = _page.Q<ListView>("task-list");
            _steps = _page.Q<ListView>("step-list");
            _spec = _page.Q<TextField>("task-spec");
            _tasks.itemsSource = _items;
            _steps.itemsSource = _rows;
            _tasks.bindItem = BindTask;
            _steps.bindItem = BindStep;
            _tasks.selectionChanged += _ => Execute(SelectItem);
            _steps.selectionChanged += _ => ShowDetail();
            var main = root.Q("main");
            main.RegisterCallback<GeometryChangedEvent>(change =>
                main.EnableInClassList("compact", change.newRect.width < 800));

            var signals = new SignalPanel(root.Q("signals-page"));

            // 三页共用导航，服务设置只在工具页展开。
            void SwitchPage(string page)
            {
                bool tools = page == "tools";
                bool tasks = page == "tasks";
                root.Q("tools-page").EnableInClassList("hidden", !tools);
                root.Q("service-settings").EnableInClassList("hidden", !tools);
                root.Q("page-tools").EnableInClassList("selected", tools);
                root.Q("page-tasks").EnableInClassList("selected", tasks);
                root.Q("page-signals").EnableInClassList("selected", page == "signals");
                signals.Show(page == "signals");
                _page.EnableInClassList("hidden", !tasks);
                if (tasks)
                    Execute(Refresh);
            }

            root.Q<Button>("page-tools").clicked += () => SwitchPage("tools");
            root.Q<Button>("page-tasks").clicked += () => SwitchPage("tasks");
            root.Q<Button>("page-signals").clicked += () => SwitchPage("signals");
            Button("task-focus").clicked += () => EditorApplication.ExecuteMenuItem("Window/General/Game");
            Button("task-config").clicked += () => SwitchPage("tools");
            Button("task-definitions").clicked += () => Browse(false, 0);
            Button("task-history").clicked += () => Browse(true, 0);
            Button("task-prev").clicked += () => Browse(_history, Math.Max(0, _offset - PageSize));
            Button("task-more").clicked += () => Browse(_history, _offset + PageSize);
            Button("task-import").clicked += () => Edit(true);
            Button("task-back").clicked += () => Edit(false);
            Button("task-save").clicked += () => Execute(Save);
            Button("task-run").clicked += () => Execute(Run);
            Button("task-stop").clicked += () => Execute(Stop);
            Button("copy-report").clicked += () =>
            {
                if (_report != null)
                    EditorGUIUtility.systemCopyBuffer = _report.ToString(Formatting.Indented);
            };
            Button("task-raw").clicked += () =>
            {
                _raw = !_raw;
                ShowDetail();
            };
            _page.schedule
                .Execute(() =>
                {
                    if (!_page.ClassListContains("hidden"))
                        Execute(Refresh);
                })
                .Every(350);
        }

        // 从已挂载的模板检索按钮。
        private Button Button(string id) => _page.Q<Button>(id);

        // 只绑定正文，溢出提示由窗口按实际截断状态处理。
        private Label Text(string id, string text)
        {
            var label = _page.Q<Label>(id);
            label.text = text;
            return label;
        }

        // 设置提示并按需占用空间。
        private void Notice(string message)
        {
            Text("task-notice", message).EnableInClassList("hidden", string.IsNullOrEmpty(message));
        }

        // 左列使用任务名称，完整运行标识保留在悬停提示。
        private void BindTask(VisualElement element, int index)
        {
            JObject item = _items[index];
            string run = (string)item["runId"];
            string name = (string)item["name"] ?? run ?? "未命名任务";
            element.Q<Label>("value").text = name;
            element.tooltip = name + "\n" + (run ?? (string)item["taskId"]);
            var version = element.Q<Label>("version");
            string status = (string)item["status"];
            version.text = run == null ? $"v{item["revision"]}" : TaskDisplay.Status(status);
            TaskDisplay.Tint(version, status);
        }

        // 复用行时始终覆盖上一次的状态色、键帽、标题和耗时。
        private void BindStep(VisualElement element, int index)
        {
            JObject row = _rows[index];
            string status = (string)row["status"];
            element.Q<Label>("step-index").text = (index + 1).ToString("00");
            element.Q<Label>("value").text = (string)row["id"];
            element.Q<Label>("step-action").text = TaskDisplay.Action(ActionAt(index));
            element.Q<Label>("step-time").text = TaskDisplay.Time(row["elapsedMs"]);
            var result = element.Q<Label>("step-status");
            result.text = TaskDisplay.Status(status);
            TaskDisplay.Tint(result, status);
        }

        // 优先使用当次运行的动作，兼容只有定义的旧报告。
        private JToken ActionAt(int index) => _rows[index]["action"] ?? DefinitionAt(index)?["action"];

        // 旧版单独提交的临时任务可能没有可用的原始定义。
        private JToken DefinitionAt(int index)
        {
            if (_definitions == null)
                return null;
            if (index >= _definitions.Count)
                return null;
            return _definitions[index];
        }

        // 切换目录时从目标页的第一项开始。
        private void Browse(bool history, int offset)
        {
            Edit(false);
            _offset = offset;
            _history = history;
            Button("task-history").EnableInClassList("selected", history);
            Button("task-definitions").EnableInClassList("selected", !history);
            Execute(() => RefreshList(null));
        }

        // 进入或退出 JSON 导入，保持原始选择，避免粘贴时误操作其他任务。
        private void Edit(bool editing)
        {
            _editing = editing;
            Notice("");
            _page.Q("task-editor").EnableInClassList("hidden", !editing);
            _page.Q("task-view").EnableInClassList("hidden", editing);
            _tasks.SetEnabled(!editing);
            EnableCommands();
            if (editing)
                _spec.Focus();
        }

        // 实例变更时丢弃旧标识，目录有变化时才重新读取文件。
        private void Refresh()
        {
            bool running = TQAServer.Running;
            bool allowed = TQAServer.Control;
            bool ready = TControlWindow.Current != null;
            Text("task-service", running ? "服务运行中" : "服务已停止");
            Text("task-port", TQAServer.Port.ToString());
            Text("task-access", allowed ? "允许控制" : "只读");
            Text("task-workspace", ready ? "TControl 已就绪" : "TControl 未打开");
            Button("task-focus").EnableInClassList("hidden", !EditorApplication.isPlaying || Time.timeScale != 0);
            _page.Q("task-service-dot").EnableInClassList("online", running);
            _page.Q("task-control-dot").EnableInClassList("online", allowed);
            _page.Q("task-workspace-dot").EnableInClassList("online", ready);

            string instance = running ? TQAServer.Instance : "";
            int version = running ? TQAServer.Tasks.CatalogVersion : 0;
            _activeRun = running ? TQAServer.Tasks.ActiveRunId : null;
            if (_instance != instance)
            {
                _instance = instance;
                _offset = 0;
                Notice("");
                RefreshList(null);
            }
            else if (_version != version)
            {
                string key = (string)_selected?[_history ? "runId" : "taskId"];
                RefreshList(key);
            }
            else if ((string)_report?["status"] == "Running")
            {
                ShowReport(ReadRun((string)_report["runId"]));
            }
            EnableCommands();
        }

        // 读取摘要，保留当前运行，不因另一客户端创建任务而跳到别的步骤。
        private void RefreshList(string preferred)
        {
            _tasks.SetSelectionWithoutNotify(Array.Empty<int>());
            _items.Clear();
            int? next = null;
            bool running = TQAServer.Running;
            if (running)
            {
                JObject result = Call("inspect", new JObject
                {
                    ["section"] = _history ? "runs" : "tasks", ["offset"] = _offset, ["limit"] = PageSize
                });
                foreach (JObject item in result["items"])
                    _items.Add(item);
                next = (int?)result["nextOffset"];
            }
            _version = running ? TQAServer.Tasks.CatalogVersion : 0;
            _tasks.RefreshItems();
            bool empty = _items.Count == 0;
            _tasks.EnableInClassList("hidden", empty);
            string message = !running ? "请在 AI 配置中启动服务" : _history ? "暂无运行记录" : "还没有保存的任务";
            Text("task-empty", message).EnableInClassList("hidden", !empty);
            Text("task-page", (_offset / PageSize + 1).ToString());
            Button("task-more").SetEnabled(next.HasValue);
            Button("task-prev").SetEnabled(_offset > 0);
            int index = _items.FindIndex(item => (string)item[_history ? "runId" : "taskId"] == preferred);
            if (index < 0 && !empty)
                index = 0;
            if (index >= 0)
                _tasks.SetSelectionWithoutNotify(new[] { index });

            // 历史刷新时保留当前步骤和原始数据视图。
            if (_history && index >= 0 && preferred != null && (string)_items[index]["runId"] == preferred)
            {
                _selected = _items[index];
                ShowReport(ReadRun(preferred));
                EnableCommands();
                return;
            }

            // 保存列表中查看运行时，即使目录刷新也保留当前修订的结果。
            if (!_history && index >= 0 && _report != null && preferred != null)
            {
                var item = _items[index];
                if ((string)item["taskId"] == (string)_report["taskId"] &&
                    (int?)item["revision"] == (int?)_report["revision"])
                {
                    _selected = item;
                    ShowReport(ReadRun((string)_report["runId"]));
                    EnableCommands();
                    return;
                }
            }
            SelectItem();
        }

        // 读取选中的精确修订或历史快照，加载时优先展开首个异常步骤。
        private void SelectItem()
        {
            _selected = _tasks.selectedItem as JObject;
            _report = null;
            _definitions = null;
            _raw = false;
            _steps.SetSelectionWithoutNotify(Array.Empty<int>());
            if (_selected == null)
            {
                SetRows(null, false);
            }
            else if (_history)
            {
                string id = (string)_selected["runId"];
                ShowReport(ReadRun(id));
                _definitions = TQAServer.Tasks.RunSteps(id);
                ShowDetail();
            }
            else
            {
                JObject definition = Call("get", RevisionArgs(_selected));
                _definitions = (JArray)definition["spec"]["steps"];
                SetRows(_definitions, false);
            }
            EnableCommands();
        }

        // 刷新报告时保留用户查看的步骤，切换运行或刚结束时定位异常。
        private void ShowReport(JObject report)
        {
            bool changedRun = (string)_report?["runId"] != (string)report["runId"];
            bool finished = (string)_report?["status"] == "Running" && (string)report["status"] != "Running";
            _report = report;
            SetRows((JArray)report["steps"], changedRun || finished);
        }

        // 渲染任务头与进度，缺少实际报告时保持可审查的步骤计划。
        private void SetRows(JArray rows, bool locate)
        {
            int index = _steps.selectedIndex;
            _rows.Clear();
            if (rows != null)
            {
                foreach (JObject row in rows)
                    _rows.Add(row);
            }
            _steps.RefreshItems();
            string title = (string)_report?["name"] ?? (string)_selected?["name"] ?? "任务详情";
            Text("task-title", title);
            string status = (string)_report?["status"];
            TaskDisplay.Tint(Text("run-result", TaskDisplay.Status(status)), status);
            int count = _rows.Count;
            int position = _rows.FindIndex(row => (string)row["id"] == (string)_report?["stepId"]);
            Text("run-progress", position < 0 ? $"共 {count} 步" : $"{position + 1} / {count} 步");
            Text("run-time", _report == null ? "" : TaskDisplay.Time(_report["elapsedMs"]));
            string hint = (string)_report?["reason"];
            if (position >= 0 && status == "Running")
                hint = (string)_rows[position]["waitingFor"];
            Text("run-wait", hint == "OK" ? "" : hint ?? "");
            _steps.EnableInClassList("hidden", count == 0);
            Text("steps-empty", TQAServer.Running ? "选择任务或导入 JSON" : "启动服务后查看任务和执行结果")
                .EnableInClassList("hidden", count != 0);

            if (locate)
            {
                index = _rows.FindIndex(row => (string)row["status"] is
                    "Failed" or "Blocked" or "Inconclusive" or "Canceled" or "Cancelled" or "Running");
            }
            if (index < 0 || index >= count)
                index = 0;
            if (count > 0)
            {
                _steps.SetSelectionWithoutNotify(new[] { index });
                if (locate)
                    _steps.ScrollToItem(index);
            }
            ShowDetail();
        }

        // 展示当前步骤的判据、实际值和证据，保留可切换的原始数据。
        private void ShowDetail()
        {
            int index = _steps.selectedIndex;
            bool valid = index >= 0 && index < _rows.Count;
            JObject row = valid ? _rows[index] : null;
            bool raw = valid && _raw;
            Button("task-raw").SetEnabled(valid);
            Button("task-raw").text = raw ? "查看摘要" : "原始 JSON";
            Text("step-detail", raw ? row.ToString(Formatting.Indented) : "").EnableInClassList("hidden", !raw);
            string status = (string)row?["status"];
            string reason = (string)_report?["reason"];
            bool failed = status is "Failed" or "Blocked" or "Inconclusive" or "Canceled" or "Cancelled";
            string caption = failed ? TaskDisplay.Reason(reason) : (string)row?["waitingFor"] ?? TaskDisplay.Status(status);
            var heading = Text("detail-status", valid ? caption : "选择步骤查看输入、预期和实际结果");
            TaskDisplay.Tint(heading, status);
            heading.EnableInClassList("hidden", raw);
            _page.Q("detail-values").EnableInClassList("hidden", raw || !valid);
            _page.Q("detail-input").EnableInClassList("hidden", raw || !valid);
            _page.Q("detail-evidence").EnableInClassList("hidden", raw || !valid);
            if (!valid)
                return;
            if (raw)
                return;
            JToken definition = DefinitionAt(index);
            bool before = TaskDisplay.WaitingBefore(row);
            string input = TaskDisplay.Input(ActionAt(index), row["input"]);
            Text("detail-input", (before ? "尚未输入    " : "输入    ") + input);
            JToken expected = before ? definition?["before"] : definition?["qa"] ?? row["qa"] ?? row["expected"];
            Text("detail-expected", (before ? "前置    " : "预期    ") + TaskDisplay.Values(expected));
            string actual = TaskDisplay.Actual(row[before ? "before" : "actual"]);
            // 顺序规则一条日志只推进一个位置，截断时不猜测剩余进度。
            if (!before && expected is JObject rules && rules["sequence"] is JArray sequence && row["evidence"] is JArray matches
                && sequence.Count <= 8 && reason != "FORBIDDEN_LOG")
            {
                actual = $"依次命中 {matches.Count} / {sequence.Count} 条";
                if (status == "Failed" && matches.Count < sequence.Count)
                    actual += $"\n缺少第 {matches.Count + 1} 条日志";
            }
            Text("detail-actual", "实测    " + actual);
            JToken forbidden = failed ? _report?["forbidden"] : null;
            Text("detail-evidence", TaskDisplay.Evidence(row, forbidden));
        }

        // 严格解析 JSON，保存后选中刚生成的任务。
        private void Save()
        {
            using var input = new StringReader(_spec.value ?? "");
            using var reader = new JsonTextReader(input) { DateParseHandling = DateParseHandling.None, MaxDepth = 16 };
            JObject spec = JObject.Load(reader, new JsonLoadSettings
            {
                DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
            });
            if (reader.Read())
                throw new JsonReaderException("任务定义后存在额外内容");
            JObject result = Call("create", new JObject { ["spec"] = spec, ["requestId"] = RequestId() });
            _spec.SetValueWithoutNotify("");
            Edit(false);
            _history = false;
            _offset = 0;
            Button("task-definitions").AddToClassList("selected");
            Button("task-history").RemoveFromClassList("selected");
            RefreshList((string)result["taskId"]);
            Notice($"已保存 {result["name"]} v{result["revision"]}");
        }

        // 启动确定的已保存修订。临时运行不得按任务 ID 猜测重放。
        private void Run()
        {
            JObject args = RevisionArgs(_selected);
            args["requestId"] = RequestId();
            JObject result = Call("run", args);
            _activeRun = (string)result["runId"];
            Notice("");
            if (_history)
            {
                _offset = 0;
                RefreshList(_activeRun);
            }
            else
            {
                ShowReport(ReadRun(_activeRun));
            }
            EnableCommands();
        }

        // 按当前可见的活动标识终止，仅切换到对应的运行报告。
        private void Stop()
        {
            string run = _activeRun;
            if (run == null)
                return;
            Call("cancel", new JObject { ["runId"] = run, ["requestId"] = RequestId() });
            _activeRun = null;
            Browse(true, 0);
        }

        // 读取带终态证据的独立快照。
        private static JObject ReadRun(string id) => Call("get", new JObject { ["runId"] = id });

        // 显示命令异常，并让下一次用户操作仍可执行。
        private void Execute(Action command)
        {
            try
            {
                command();
            }
            catch (Exception error)
            {
                Notice(error.Message);
            }
        }

        // 服务未授权时允许查看历史，写入和停止状态按实际持有的运行同步。
        private void EnableCommands()
        {
            bool writable = TQAServer.Running && TQAServer.Control;
            bool saved = !_history || (bool?)_selected?["saved"] == true;
            bool canRun = writable && !_editing && saved && _selected?["revision"] != null && _activeRun == null;
            Button("task-run").SetEnabled(canRun);
            Button("task-stop").SetEnabled(writable && _activeRun != null);
            Button("task-stop").tooltip = _activeRun == null ? "暂无活动运行" : "停止当前运行 " + _activeRun;
            Button("task-save").SetEnabled(writable);
            Button("copy-report").SetEnabled(_report != null && !_editing);
            Button("task-run").tooltip = writable ? "运行选中的已保存修订" : "请在 AI 配置中启动服务并允许控制";
        }

        // 通过与 HTTP、MCP 相同的目标校验及授权入口调用。
        private static JObject Call(string operation, JObject args)
        {
            JObject target = TQATools.Target();
            target.Merge(args);
            string name = "tqa_task_" + operation;
            TQATools.Validate(name, target);
            return (JObject)TQATools.Execute(name, target);
        }

        // 将已选修订作为参数副本发给服务。
        private static JObject RevisionArgs(JObject row) => new JObject
        {
            ["taskId"] = row["taskId"].DeepClone(), ["revision"] = row["revision"].DeepClone()
        };

        // 每次用户操作各自生成一次写请求编号。
        private static string RequestId() => Guid.NewGuid().ToString("N");
    }
}
