using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TControl;

namespace TQA.Editor
{
    internal sealed class TaskInput
    {
        // 当前任务持有的控制凭据，仅在编辑器主线程使用。
        private string _lease;
        // 申请控制时的驱动。
        private Driver _driver;
        // 当前步骤在驱动中的执行编号。
        internal string Run { get; private set; }

        // 通过旧工具与任务共用的入口取得独占输入。
        internal void Acquire()
        {
            var window = TControlWindow.Current;
            _lease = ControlTools.Acquire(window);
            _driver = window.InputDriver;
        }

        // 检查当前任务仍持有未过期的控制权，根据运行时刻决定是否续期。
        internal bool Owns(bool renew) => renew ? ControlTools.Renew(_lease) : ControlTools.Owns(_lease);

        // 输入更新回调内只读检查租约，不能重入停止设备。
        internal bool Live(double now) => ControlTools.Live(_lease, now);

        // 投递本步有限片段，等待实际的游戏输入更新确认边界。
        internal void Begin(Clip clip, Func<bool> firstBatch)
        {
            _driver.Play(clip, 1f, false, firstBatch);
            Run = _driver.Run;
        }

        // 读取当前 Run 的回读状态，检测控制器换轮或不完整回读。
        internal string Poll(int batchCount)
        {
            if (_driver.Run != Run)
                return "INPUT_REPLACED";
            if (_driver.FirstMismatch.HasValue)
                return "INPUT_MISMATCH";
            if (_driver.Active)
                return "Running";

            // 完成须同时具备应用批次、回读轮次和全部输入匹配。
            if (_driver.Result == "Completed" && _driver.AppliedCount == batchCount
                && _driver.ReadIndex == batchCount && _driver.ReadUpdates > 0)
                return "Completed";

            return "INPUT_INTERRUPTED";
        }

        // 复制本步骤的累计回执，不使用滚动回执队列判断是否完成。
        internal JObject Snapshot(string result) => new JObject
        {
            ["driverRun"] = Run,
            ["result"] = result,
            ["matched"] = _driver?.FirstMismatch == null && _driver?.ReadUpdates > 0,
            ["firstFrame"] = _driver?.FirstFrame,
            ["lastFrame"] = _driver?.Frame,
            ["appliedCount"] = _driver?.AppliedCount,
            ["readUpdates"] = _driver?.ReadUpdates,
            ["readIndex"] = _driver?.ReadIndex,
            ["firstMismatch"] = _driver?.FirstMismatch
        };

        // 只清理本任务持有的控制权。
        internal JObject Release()
        {
            var errors = new JArray();
            try
            {
                ControlTools.Release(_lease);
            }
            catch (Exception error)
            {
                errors.Add(error.GetType().Name);
            }
            bool inputReleased = _driver == null || _driver.Run != Run || !_driver.Active;
            bool leaseReleased = !ControlTools.Owns(_lease);
            _lease = null;
            _driver = null;
            return new JObject
            {
                ["inputReleased"] = inputReleased && errors.Count == 0,
                ["leaseReleased"] = leaseReleased, ["errors"] = errors
            };
        }
    }

    internal static class TaskClips
    {
        // 保存或内联启动时验证并冻结任务用到的当前片段。
        internal static JObject Freeze(TaskPlan plan)
        {
            var result = new JObject();
            string snapshot = null;
            int bytes = 2;
            foreach (StepPlan step in plan.Steps)
            {
                if (step.Action.Kind != TaskActionKind.PlayClip)
                    continue;
                if (snapshot == null)
                {
                    var current = TControlWindow.Current;
                    if (current == null)
                        throw new TQAFault("WINDOW_CLOSED", "冻结当前片段需要打开 TControl", 409);
                    snapshot = Files.Json(current.CurrentClip);
                }
                Clip clip = Read(snapshot, step, plan.TimeoutMs);
                var value = JObject.Parse(Files.Json(clip));
                // 步骤名只含 ASCII 标识字符，额外计算引号、冒号和分隔逗号。
                bytes += step.Id.Length + 3 + (result.Count == 0 ? 0 : 1);
                bytes += System.Text.Encoding.UTF8.GetByteCount(value.ToString(Formatting.None));
                if (bytes > 1024 * 1024)
                    throw new TQAFault("TOO_LARGE", "冻结片段合计超过 1 MiB", 413);
                result.Add(step.Id, value);
            }
            return result;
        }

        // 将任务定义转换为每一步的独立输入片段。纯观察步骤对应 null。
        internal static Clip[] Prepare(TaskPlan plan, JObject frozen)
        {
            var result = new Clip[plan.Steps.Count];
            for (int i = 0, count = result.Length; i < count; i++)
            {
                StepPlan step = plan.Steps[i];
                switch (step.Action.Kind)
                {
                    case TaskActionKind.Observe:
                        continue;
                    case TaskActionKind.PlayClip:
                        if (frozen?[step.Id] is not JObject value)
                            throw new TQAFault("INVALID_ARGUMENT", "缺少步骤的冻结片段 " + step.Id);
                        result[i] = Read(value.ToString(Formatting.None), step, plan.TimeoutMs);
                        break;
                    default:
                        result[i] = PointAction(step.Action);
                        break;
                }
            }
            return result;
        }

        // 深拷贝及验证片段的边沿、最终复位状态和执行时长。
        private static Clip Read(string snapshot, StepPlan step, int totalMs)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(snapshot) > 1024 * 1024)
                throw new TQAFault("TOO_LARGE", "冻结片段超过 1 MiB", 413);
            try
            {
                Clip clip = Files.Read<Clip>(snapshot);
                clip.Check();
                string[] keys = Array.Empty<string>();
                string[] buttons = Array.Empty<string>();
                float[] axes = Array.Empty<float>();
                bool hasInput = false;
                foreach (Batch batch in clip.Batches)
                {
                    keys = batch.Keys ?? keys;
                    buttons = batch.Buttons ?? buttons;
                    axes = batch.Axes ?? axes;
                    hasInput |= keys.Length > 0 || buttons.Length > 0 || batch.Touches.Length > 0
                        || axes.Any(axis => axis != 0);
                }

                // 输入必须有实际变化且能在片段结尾释放。
                if (!hasInput || keys.Length != 0 || buttons.Length != 0 || axes.Any(axis => axis != 0))
                    throw new InvalidDataException("片段应包含有效输入且最终复位");
                if (clip.Batches[^1].TUs + step.ObserveMs * 1000L >= Math.Min(totalMs, step.TimeoutMs) * 1000L)
                    throw new InvalidDataException("片段与观察期超过可用时限");
                return clip;
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
            {
                throw new TQAFault("INVALID_ARGUMENT", $"步骤 {step.Id} 的冻结片段无效。{error.Message}");
            }
        }

        // 将点按拆成两个独立批次。
        private static Clip PointAction(ActionPlan action)
        {
            var down = new Batch();
            var up = new Batch { TUs = action.DurationMs * 1000L };
            switch (action.Kind)
            {
                case TaskActionKind.PressKey:
                    down.Keys = new[] { action.Input };
                    up.Keys = Array.Empty<string>();
                    break;
                case TaskActionKind.PressButton:
                    down.Buttons = new[] { action.Input };
                    up.Buttons = Array.Empty<string>();
                    break;
                case TaskActionKind.Tap:
                    down.Touches = new[] { new Contact { Id = 1, Phase = "began", X = action.X, Y = action.Y } };
                    up.Touches = new[] { new Contact { Id = 1, Phase = "ended", X = action.X, Y = action.Y } };
                    break;
            }

            var clip = new Clip();
            clip.Batches.Add(down);
            clip.Batches.Add(up);
            clip.Check();
            return clip;
        }
    }
}
