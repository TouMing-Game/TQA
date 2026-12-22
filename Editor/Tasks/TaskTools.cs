using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TQA.Editor
{
    internal static partial class TQATools
    {
        // 注册窗口、HTTP 与 MCP 共用的任务工具。
        private static void RegisterTasks(JArray tools)
        {
            AddTask(tools, "inspect", "section 可查 schema、examples、environment、targets、signals 等。bool 和 trigger 仅用于 before。", new JObject
            {
                ["section"] = Choice("capabilities", "tasks", "runs", "targets", "signals",
                    "schema", "examples", "environment"),
                ["offset"] = Integer(0), ["limit"] = Integer(1, 50)
            }, new JObject
            {
                ["type"] = "object",
                ["oneOf"] = new JArray(
                    ResultShape("version:integer actions:strings conditions:strings limits:object ready:boolean " +
                        "blockers:strings inputReady:boolean inputBlockers:strings"),
                    ResultShape("schema:object"),
                    ResultShape("playing:boolean paused:boolean focused:boolean control:boolean logReady:boolean " +
                        "pendingLogs:integer windowOpen:boolean inputBusy:boolean taskBusy:boolean " +
                        "ready:boolean blockers:strings inputReady:boolean inputBlockers:strings"),
                    ResultShape("items:array nextOffset:nullableInteger"))
            });
            AddTask(tools, "validate", "传 spec 或 taskId + revision。valid 表示定义有效，runnable 表示当前可执行。", DefinitionFields(),
                ResultShape("valid:boolean runnable:boolean issues:array blockers:strings"));
            AddTask(tools, "create", "保存任务定义。编辑时同时提交 taskId 和 baseRevision。", new JObject
            {
                ["spec"] = new JObject { ["type"] = "object" }, ["taskId"] = Text(), ["baseRevision"] = Integer(1)
            }, ResultShape("taskId:string revision:integer name:string saved:boolean"), true, "spec");
            AddTask(tools, "run", "传 spec 或 taskId + revision，返回 runId。输入任务自动申请租约，无需提前 acquire。", DefinitionFields(),
                ResultShape("runId:string taskId:string revision:integer status:string saved:boolean"), true);
            AddTask(tools, "get", "只选一项查询。runId、启动 requestId 或 taskId + revision。", new JObject
            {
                ["runId"] = Text(), ["requestId"] = Text(), ["taskId"] = Text(), ["revision"] = Integer(1)
            }, new JObject
            {
                ["type"] = "object",
                ["oneOf"] = new JArray(ResultShape("runId:string taskId:string revision:integer status:string steps:array"),
                    ResultShape("taskId:string revision:integer spec:object clipSummary:object saved:boolean"))
            });
            AddTask(tools, "cancel", "取消指定运行并返回清理结果。", new JObject { ["runId"] = Text() },
                ResultShape("runId:string status:string cleanup:object"), true, "runId");
        }

        // 两种任务定义选择器共用的字段。
        private static JObject DefinitionFields() => new JObject
        {
            ["spec"] = new JObject { ["type"] = "object" }, ["taskId"] = Text(), ["revision"] = Integer(1)
        };

        // 任务工具独立声明输入，沿用 TQA 的目标检查与访问标记。
        private static void AddTask(JArray tools, string name, string description, JObject fields, JObject output,
            bool write = false, params string[] extraRequired)
        {
            fields["expectProjectId"] = Text();
            fields["expectInstanceId"] = Text();
            var required = new JArray("expectProjectId", "expectInstanceId");
            if (write)
            {
                fields["requestId"] = new JObject { ["type"] = "string", ["maxLength"] = 128, ["minLength"] = 1 };
                required.Add("requestId");
            }
            foreach (string field in extraRequired)
                required.Add(field);
            var input = new JObject
            {
                ["type"] = "object", ["properties"] = fields,
                ["required"] = required, ["additionalProperties"] = false
            };
            if (fields["spec"] != null)
                TaskCatalog.Attach(input);
            if (name is "run" or "validate" or "get")
            {
                string[] choices = name == "get" ? new[] { "runId", "requestId", "taskId" } : new[] { "spec", "taskId" };
                var alternatives = new JArray();
                foreach (string field in choices)
                    alternatives.Add(RequireFields(field));
                input["oneOf"] = alternatives;
            }
            if (fields["taskId"] != null)
            {
                string revision = name == "create" ? "baseRevision" : "revision";
                input["dependentRequired"] = new JObject
                {
                    ["taskId"] = new JArray(revision), [revision] = new JArray("taskId")
                };
            }
            tools.Add(new JObject
            {
                ["name"] = "tqa_task_" + name,
                ["description"] = description,
                ["inputSchema"] = input,
                ["outputSchema"] = output,
                ["annotations"] = new JObject { ["readOnlyHint"] = !write, ["openWorldHint"] = false }
            });
        }

        // 保持根地址、MCP 资源和仅有工具调用能力的客户端获得相同的操作指南。
        private static void AppendTaskGuide(StringBuilder text)
        {
            text.AppendLine("## 自动化任务");
            text.AppendLine("先调用 tqa_task_inspect，每次传一个 section。默认 capabilities 报告动作、条件和限额。");
            text.AppendLine("section=environment 查播放、暂停、前台、日志、权限和工作区。ready 用于纯观察，inputReady 用于输入。");
            text.AppendLine("section=schema 返回 schema 字段中的完整 spec 结构。section=examples 返回 items[].spec 和适用条件 note。");
            text.AppendLine("tasks、runs、targets、signals、examples 传 offset 和 limit 分页，默认 20，最多 50，nextOffset 为 null 时结束。");
            text.AppendLine("先用 targets 确认 UI 和状态的注册名与类型。模板中的项目字段和坐标需按实际场景替换。");
            text.AppendLine("每个 spec 包含 version=1、name、timeoutMs 和 steps。每步需要唯一 id、action、qa、timeoutMs。");
            text.AppendLine("action.type 可用 observe、press（key 或 button 二选一）、tap（左上角原点，x/y 为 0～1）、playClip（source=current）。");
            text.AppendLine("press 和 tap 的 durationMs 默认 80。每步时限包含前置等待、动作和观察期，且受总时限限制。");
            text.AppendLine("### 前置条件与信号");
            text.AppendLine("section=signals 查看游戏已发布的 name、type、value 或 pending、lastFrame 和 consumedFrame。查询不会消费触发。");
            text.AppendLine("before 允许单条 ui、state、bool、trigger 或一层 all/any。信号仅用于 before，不会启动任务。");
            text.AppendLine(@"组合示例 `{""before"":{""all"":[{""bool"":{""name"":""Battle.Ready"",""equals"":true}},{""trigger"":""Battle.Started""}]}}`。");
            text.AppendLine("Bool 持续有效，未定义不等于 false。启动任务清除旧 Trigger，本轮可提前触发，重复触发合并。");
            text.AppendLine("动作放行才消费。all 消费全部命中触发，any 仅选首个命中分支。步骤报告的 consumedTriggers 列出消费记录。");
            text.AppendLine("### 断言、执行与取证");
            text.AppendLine("qa 可用 log（可附 count）、ui、state 或一层 all/any。sequence 按顺序匹配日志，noLog 要求正数 observeMs。");
            text.AppendLine("ui 指定 target 和 active、interactable 或 text。state 指定 target 和同类型 equals。默认 failOn 为新增 Error、Exception、Assert。");
            text.AppendLine("最小观察任务可作为 tqa_task_validate 的 spec");
            text.AppendLine("```json");
            text.AppendLine(TaskCatalog.Observe().ToString(Formatting.None));
            text.AppendLine("```");
            text.AppendLine("tqa_task_validate 与 tqa_task_run 二选一传 spec 或 taskId + revision。先核对 valid、issues、runnable、blockers。");
            text.AppendLine("tqa_task_create 只保存 spec，更新须同时给 taskId 和 baseRevision。create、run、cancel 需允许控制和各自唯一的 requestId。");
            text.AppendLine("run 传 spec 为临时运行。输入任务需打开 TControl，自动申请、续期和释放租约。先释放手动租约，不要提前 acquire。");
            text.AppendLine("tqa_task_get 传 runId 读取 status、steps、evidence 和 cleanup。Running 时稍后再查，只有 Passed 表示通过。");
            text.AppendLine("get 也可单独传启动 requestId 查询本实例回执，或传 taskId + revision 读取定义。tqa_task_cancel 必须指定 runId。");
            text.AppendLine("### 异常处理");
            text.AppendLine("CONTROL_DISABLED 需用户授权。BUSY 先查 environment 与 runs，WINDOW_CLOSED 检查输入工作区，PENDING_LOGS 等待日志提交。");
            text.AppendLine("PRECONDITION_TIMEOUT 查看步骤 before 与 missing。SIGNAL_UNDEFINED 先核对发布时机，SIGNAL_TYPE_MISMATCH 核对类型。");
            text.AppendLine("同实例重试相同任务写入复用原 requestId。REQUEST_CONFLICT 先核对原参数。INSTANCE_MISMATCH 重读 Skill 和运行历史，禁止自动重放。");
        }

        // 为工具发现提供能直接替换标识的最小示例。
        private static void TaskExample(string name, JObject args)
        {
            switch (name)
            {
                case "tqa_task_inspect":
                    args["section"] = "capabilities";
                    break;
                case "tqa_task_validate":
                case "tqa_task_create":
                    args["spec"] = TaskCatalog.Observe();
                    if (name == "tqa_task_create")
                        args["requestId"] = "<唯一请求 ID>";
                    break;
                case "tqa_task_run":
                    args["taskId"] = "<create.taskId>";
                    args["revision"] = 1;
                    args["requestId"] = "<唯一请求 ID>";
                    break;
                case "tqa_task_cancel":
                    args["requestId"] = "<唯一请求 ID>";
                    args["runId"] = "<run.runId>";
                    break;
                case "tqa_task_get":
                    args["runId"] = "<run.runId>";
                    break;
            }
        }
    }
}
