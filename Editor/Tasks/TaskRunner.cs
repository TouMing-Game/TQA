using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using TControl;
using TDebug;
using UnityEditor;
using UnityEditorInternal;
using DebugLog = TDebug.TDebug;

namespace TQA.Editor
{
    internal sealed class TaskRunner
    {
        // 活动运行所用的任务计划和冻结输入。
        private readonly TaskPlan _plan;
        // 每个步骤的实际输入，观察步骤为空。
        private readonly Clip[] _clips;
        // 运行对应的唯一编号。
        internal string Id { get; }
        // 输入端与租约生命周期。
        private readonly TaskInput _input = new TaskInput();
        // 运行内持续消费提交到 TDebug 的日志。
        private readonly TaskLogCursor _logs;
        // 缓存消费委托，空闲 Tick 不为扫描分配委托。
        private readonly Action<long, LoggerSnapshot> _visit;
        // 运行时间起点和总截止点，单位秒。
        private readonly double _started;
        // 排他的总时限，使用编辑器单调时钟。
        private readonly double _deadline;
        // 只有实际输入任务才会占用控制权。
        private readonly bool _hasInput;
        // 当前运行的报告，调用方只能读取独立快照。
        private readonly JObject _report;
        // 报告中按定义顺序排列的步骤。
        private readonly JArray _steps;
        // 首个运行级反例的证据。
        private JObject _forbidden;
        // 当前步骤的判据状态，动作边界建立后才有值。
        private TaskMatcher _matcher;
        // 连续观察窗口，每步重建。
        private ObservationWindow _observation;
        // 同一批次采样按目标缓存，避免不同条件看到同一目标的不同值。
        private readonly Dictionary<TaskTargets.Entry, TaskSample> _samples = new Dictionary<TaskTargets.Entry, TaskSample>();
        // 缓存调用委托，运行中只取样一次同一目标。
        private readonly Func<TaskSampleRule, bool> _matchSample;
        // 每次采样重选待消费的触发，只有动作实际开始才提交。
        private readonly TaskBefore _before = new TaskBefore();
        // 当前执行阶段是否仍满足前置条件。
        private bool _beforeReady;
        // 当前取样捕获的目标故障。
        private string _sampleFault;
        // 当前采样关联的运行报告字段。
        private JObject _sampleValues;
        // 未满足的采样目标名称，取自当帧谓词的实际结果。
        private readonly JArray _missingSamples = new JArray();
        // 连续观察开始时的游戏帧。
        private int? _observedFrame;
        // 当前步骤的起点，单位秒。
        private double _stepStarted;
        // 当前步骤的排他截止点，单位秒。
        private double _stepDeadline;
        // 最晚应再次续租的时间点，单位秒。
        private double _renewAt;
        // 当前已进入的步骤索引。
        private int _index = -1;
        // 标识驱动正在准备或执行当前动作。
        private bool _dispatched;
        // 标识至少一次首批回调因待提交日志而延后。
        private bool _pendingAtBoundary;
        // 至少有一条步骤证据因容量上限而省略。
        private bool _evidenceTruncated;
        // 当前步骤的报告节点。
        private JObject Current => _index >= 0 && _index < _steps.Count ? (JObject)_steps[_index] : null;
        // 本轮是否已完成清理和结算。
        internal bool Finished { get; private set; }
        // 本轮状态。
        internal string Status => (string)_report["status"];

        // 在接受运行时固定定义、预算和日志基线。申请输入仍在第一轮 Tick 中进行。
        internal TaskRunner(string id, JObject definition, TaskPlan plan, Clip[] clips, double started)
        {
            Id = id;
            _plan = plan;
            _clips = clips;
            _started = started;
            _deadline = _started + plan.TimeoutMs / 1000d;
            _logs = new TaskLogCursor();
            _visit = Visit;
            _matchSample = MatchSample;
            _hasInput = Array.Exists(clips, clip => clip != null);
            _steps = new JArray();
            foreach (StepPlan step in plan.Steps)
            {
                _steps.Add(new JObject
                {
                    ["id"] = step.Id, ["status"] = "Pending", ["evidence"] = new JArray(),
                    ["action"] = definition["spec"]["steps"][_steps.Count]["action"].DeepClone()
                });
            }
            _report = new JObject
            {
                ["name"] = plan.Name,
                ["runId"] = Id, ["taskId"] = definition["taskId"].DeepClone(),
                ["revision"] = definition["revision"].DeepClone(), ["saved"] = definition["saved"].DeepClone(),
                ["status"] = "Running", ["phase"] = "Preparing",
                ["cleanup"] = JValue.CreateNull(), ["steps"] = _steps,
                ["historyGeneration"] = _logs.Generation, ["historyStart"] = _logs.Baseline,
                ["captureMinLevel"] = DebugLog.CaptureMinLevel, ["defaultLevel"] = DebugLog.DefaultLevel
            };
        }

        // 在当前帧复制有界报告，避免修改活动运行内部状态。
        internal JObject Snapshot()
        {
            var result = (JObject)_report.DeepClone();
            if (!Finished)
                UpdateClock(result, EditorApplication.timeSinceStartup);
            return result;
        }

        // 处理一个编辑器更新，任何阶段最多投递一次步骤动作。
        internal void Tick(double now)
        {
            if (Finished)
                return;
            try
            {
                TickCore(now);
            }
            catch (TQAFault fault)
            {
                Finish(_index < 0 ? "Blocked" : "Inconclusive", fault.Code, now);
            }
            catch (Exception error)
            {
                _report["exception"] = error.GetType().Name;
                Finish("Inconclusive", "TASK_EXCEPTION", now);
            }
        }

        // 先裁决授权和证据，再处理超时、输入与通过条件。
        private void TickCore(double now)
        {
            if (!TQAServer.Control)
            {
                Finish("Inconclusive", "CONTROL_REVOKED", now);
                return;
            }
            if (!EditorApplication.isPlaying || EditorApplication.isPaused || !InternalEditorUtility.isApplicationActive)
            {
                Finish(_index < 0 ? "Blocked" : "Inconclusive", "PLAY_SESSION_UNAVAILABLE", now);
                return;
            }
            if (_hasInput && _index >= 0 && !_input.Owns(now < _deadline && now >= _renewAt))
            {
                Finish("Inconclusive", "LEASE_LOST", now);
                return;
            }
            if (now >= _renewAt)
                _renewAt = now + 10;

            TaskLogState logs = _logs.Drain(256, _visit);
            if (_forbidden != null || _matcher?.Forbidden != null)
            {
                if (_forbidden != null)
                    _report["forbidden"] = _forbidden;
                Finish("Failed", "FORBIDDEN_LOG", now);
                return;
            }
            if (HandleLogFailure(logs, now))
                return;

            bool drained = logs == TaskLogState.Drained;
            if (now >= _deadline || (_index >= 0 && now >= _stepDeadline))
            {
                if (!drained)
                {
                    Finish("Inconclusive", logs == TaskLogState.Pending ? "PENDING_LOGS" : "UNREAD_LOGS", now);
                    return;
                }
                if (_pendingAtBoundary && _matcher == null)
                {
                    Finish("Inconclusive", "PENDING_LOGS", now);
                    return;
                }
                if (_matcher == null)
                {
                    Finish("Blocked", !_beforeReady ? "PRECONDITION_TIMEOUT" : "ACTION_NOT_DISPATCHED", now);
                    return;
                }
                // 已投递的输入缺少完整回读时，不能把超时归为业务断言失败。
                if (_clips[_index] != null && Current["input"] == null)
                {
                    Finish("Inconclusive", "INPUT_INCOMPLETE", now);
                    return;
                }
                Finish("Failed", (string)_report["phase"] == "Observing" ?
                    "OBSERVATION_TIMEOUT" : "EXPECTATION_TIMEOUT", now);
                return;
            }

            if (_index < 0)
            {
                if (_hasInput)
                    _input.Acquire();
                EnterStep(now);
                return;
            }
            if (_matcher == null)
            {
                StepPlan step = _plan.Steps[_index];
                _beforeReady = CheckBefore(step, now);
                if (Finished || !_beforeReady)
                    return;
            }

            if (!_dispatched)
            {
                if (!drained)
                    return;
                _dispatched = true;
                SetPhase("AwaitingEvidence", "输入回执与日志");
                Clip clip = _clips[_index];
                if (clip == null)
                    _dispatched = OpenBoundary();
                else
                    _input.Begin(clip, OpenBoundary);
                return;
            }

            Clip input = _clips[_index];
            string state = input == null ? "Completed" : _input.Poll(input.Batches.Count);
            bool inputDone = state == "Completed";
            if (input != null && state != "Running")
                Current["input"] = _input.Snapshot(state);
            if (!inputDone && state != "Running")
            {
                Finish("Inconclusive", state, now);
                return;
            }

            StepPlan active = _plan.Steps[_index];
            BeginSamples();
            bool satisfied = _matcher?.Satisfied(_matchSample) == true;
            if (_sampleValues.HasValues)
                Current["actual"] = _sampleValues;
            if (CheckSampleFault(now))
                return;
            if (inputDone && satisfied)
            {
                SetPhase("Observing", "观察期与增量日志");
                _observedFrame ??= UnityEngine.Time.frameCount;
            }
            else
            {
                _observedFrame = null;
                SetPhase("AwaitingEvidence", inputDone ? "等待判定条件" : "等待输入回执");
            }

            // 状态观察需由后续游戏帧确认，纯日志观察可按单调时钟完成。
            bool sampledFresh = !_sampleValues.HasValues || active.ObserveMs == 0 ||
                (_observedFrame.HasValue && _observedFrame != UnityEngine.Time.frameCount);
            if (!_observation.Ready(Milliseconds(now - _started), active.ObserveMs,
                inputDone, satisfied, drained && sampledFresh))
                return;

            CompleteStep("Passed", now);
            if (_index + 1 == _steps.Count)
                Finish("Passed", "OK", now);
            else
                EnterStep(now);
        }

        // 检测日志在本轮是否仍完整。
        private bool HandleLogFailure(TaskLogState logs, double now)
        {
            string reason = logs switch
            {
                TaskLogState.CaptureChanged => "CAPTURE_CHANGED",
                TaskLogState.Reset => "HISTORY_RESET",
                TaskLogState.Dropped => "DROPPED_LOGS",
                TaskLogState.Gap => "HISTORY_GAP",
                _ => null
            };
            if (reason == null)
                return false;
            Finish("Inconclusive", reason, now);
            return true;
        }

        // 进入新步骤并开始计时，旧步骤的匹配状态不复用。
        private void EnterStep(double now)
        {
            _index++;
            _stepStarted = now;
            StepPlan step = _plan.Steps[_index];
            _stepDeadline = Math.Min(_deadline, now + step.TimeoutMs / 1000d);
            _matcher = null;
            _observation = new ObservationWindow();
            _dispatched = false;
            _pendingAtBoundary = false;
            _evidenceTruncated = false;
            _observedFrame = null;
            _sampleValues = null;
            _beforeReady = step.Before.Count == 0;
            var expected = new JObject();
            foreach (LogRule rule in step.Logs)
            {
                if (rule.Sample != null)
                    expected[rule.Sample.Target.Id] = rule.Sample.Expected();
            }
            if (expected.HasValues)
                Current["expected"] = expected;
            Current["status"] = "Running";
            _report["stepId"] = step.Id;
            SetPhase(_beforeReady ? "Dispatching" : "WaitingBefore", _beforeReady ? "干净日志边界" : "前置条件");
        }

        // 首批输入前记录已提交日志边界，积压时不启动当前动作。
        private bool OpenBoundary()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now >= _stepDeadline)
                return false;
            if (!_beforeReady)
                return false;
            if (_hasInput && !_input.Live(now))
                return false;
            if (!TQAServer.Control || !EditorApplication.isPlaying || EditorApplication.isPaused)
                return false;
            if (!InternalEditorUtility.isApplicationActive)
                return false;
            if (DebugLog.HistoryGeneration != _logs.Generation || _logs.Dropped != 0)
                return false;
            if (!DebugLog.Enabled || DebugLog.CaptureMinLevel != (int)_report["captureMinLevel"]
                || DebugLog.DefaultLevel != (int)_report["defaultLevel"])
                return false;
            if (DebugLog.PendingCount != 0)
            {
                _pendingAtBoundary = true;
                return false;
            }
            StepPlan step = _plan.Steps[_index];
            // 输入驱动可能在后续帧才放行首批，需要重新检查布尔状态和已撤销的触发。
            if (_clips[_index] != null)
            {
                _beforeReady = CheckBefore(step, now);
                if (!_beforeReady)
                    return false;
            }
            _matcher = new TaskMatcher(step, DebugLog.HistoryWritten);
            _before.Consume(Current);
            return true;
        }

        // 取样并组合所有前置条件，要求它们在一次采样中成立。
        private bool CheckBefore(StepPlan step, double now)
        {
            if (step.Before.Count == 0)
                return true;

            BeginSamples();
            bool satisfied = _before.Evaluate(step, _matchSample, _sampleValues, _missingSamples);
            Current["before"] = _sampleValues;
            if (CheckSampleFault(now))
                return false;
            if (!satisfied)
                SetPhase("WaitingBefore", "前置条件");
            return satisfied;
        }

        // 开始一批同帧目标取样。
        private void BeginSamples()
        {
            _samples.Clear();
            _sampleFault = null;
            _missingSamples.Clear();
            _sampleValues = new JObject();
        }

        // 读取当前批次的目标值与帧号，并判定本条条件。
        private bool MatchSample(TaskSampleRule rule)
        {
            if (!_samples.TryGetValue(rule.Target, out TaskSample sample))
            {
                sample = rule.Target.Read();
                _samples.Add(rule.Target, sample);
                _sampleValues[rule.Target.Id] = new JObject
                {
                    ["frame"] = UnityEngine.Time.frameCount, ["value"] = sample.Value,
                    ["valueType"] = rule.Target.ValueType.Name, ["reason"] = sample.Reason
                };
            }

            if (sample.Reason is "AMBIGUOUS_TARGET" or "TARGET_READ_ERROR")
                _sampleFault ??= sample.Reason;
            bool matched = rule.Matches(sample);
            if (!matched)
                _missingSamples.Add(rule.Target.Id);
            return matched;
        }

        // 解析故障不能被当成业务反例或满足条件。
        private bool CheckSampleFault(double now)
        {
            if (_sampleFault == null)
                return false;
            Finish(_matcher == null ? "Blocked" : "Inconclusive", _sampleFault, now);
            return true;
        }

        // 先匹配全局禁止条件，再为当前步骤收集有限的匹配证据。
        private void Visit(long sequence, LoggerSnapshot row)
        {
            if (_forbidden == null)
            {
                foreach (var fail in _plan.FailOn)
                {
                    if (!fail(row))
                        continue;
                    _forbidden = Evidence(sequence, row);
                    break;
                }
            }

            if (_matcher?.Accept(sequence, row) != true)
                return;
            var evidence = (JArray)Current["evidence"];
            if (_matcher.Forbidden.HasValue)
            {
                _report["forbidden"] = Evidence(sequence, row);
                return;
            }
            if (evidence.Count < 8)
                evidence.Add(Evidence(sequence, row));
            else
                _evidenceTruncated = true;
        }

        // 记录定位字段和长度受限的正文，匹配本身使用原始消息。
        private JObject Evidence(long sequence, LoggerSnapshot row)
        {
            string message = row.Message ?? "";
            return new JObject
            {
                ["id"] = _logs.Generation + ":" + sequence, ["frame"] = row.Frame,
                ["time"] = row.Time, ["type"] = row.LogType.ToString(), ["tag"] = Limit(row.Tag, 128),
                ["file"] = Limit(row.Source.FileName, 256), ["line"] = row.Source.LineNumber,
                ["message"] = Limit(message, 240), ["truncated"] = message.Length > 240
            };
        }

        // 限制证据的单个文本字段。
        private static string Limit(string value, int max)
        {
            if (value == null)
                return "";
            if (value.Length <= max)
                return value;
            if (char.IsHighSurrogate(value[max - 1]))
                max--;
            return value.Substring(0, max);
        }

        // 更新运行和当前步骤的实时等待原因。
        private void SetPhase(string phase, string waitingFor)
        {
            // 同阶段切换步骤或改变等待原因时也必须更新当前行。
            if ((string)Current["phase"] == phase && (string)Current["waitingFor"] == waitingFor)
                return;
            _report["phase"] = phase;
            Current["phase"] = phase;
            Current["waitingFor"] = waitingFor;
        }

        // 结算当前步骤并移除动态等待字段。
        private void CompleteStep(string status, double now)
        {
            Current["status"] = status;
            Current["elapsedMs"] = Milliseconds(now - _stepStarted);
            Current["evidenceTruncated"] = _evidenceTruncated;
            Current.Remove("phase");
            Current.Remove("waitingFor");
        }

        // 任何终态都经过同一清理路径，避免通过后残留输入。
        internal void Finish(string status, string reason, double now)
        {
            if (Finished)
                return;

            Finished = true;
            if (Current != null && (string)Current["status"] == "Running")
            {
                if (_dispatched && _clips[_index] != null && Current["input"] == null)
                    Current["input"] = _input.Snapshot(reason);
                if (_sampleValues != null && _missingSamples.Count > 0)
                    Current["missing"] = _missingSamples.DeepClone();
                CompleteStep(status, now);
            }

            foreach (JObject step in _steps)
            {
                if ((string)step["status"] == "Pending")
                    step["status"] = "Skipped";
            }

            JObject cleanup = _input.Release();
            // 清理结果不完整时不能将本轮结算为通过。
            if (status == "Passed" && (!(bool)cleanup["inputReleased"] || !(bool)cleanup["leaseReleased"]))
            {
                status = "Inconclusive";
                reason = "CLEANUP_FAILED";
            }

            _report["cleanup"] = cleanup;
            _report["status"] = status;
            _report["reason"] = reason;
            _report.Remove("phase");
            UpdateClock(_report, now);
            _matcher = null;
        }

        // 为快照和终态填充采集与时间统计。
        private void UpdateClock(JObject report, double now)
        {
            report["elapsedMs"] = Milliseconds(now - _started);
            report["historyEnd"] = _logs.Seen;
            report["scannedCount"] = _logs.Scanned;
            report["droppedDelta"] = _logs.Dropped;
            if (!Finished)
                report["remainingMs"] = Milliseconds((_index < 0 ? _deadline : _stepDeadline) - now);
        }

        // 将单调秒差变为非负毫秒。
        private static long Milliseconds(double seconds) => Math.Max(0, (long)(seconds * 1000d));
    }
}
