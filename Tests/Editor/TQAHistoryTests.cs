using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TQA.Editor;
using DebugLog = TDebug.TDebug;

namespace TQA.Tests
{
    /// <summary>验证从运行时到 AI 查询的完整历史语义。</summary>
    public sealed class TQAHistoryTests
    {
        /// <summary>测试前的采集开关。</summary>
        private bool _enabled;
        /// <summary>测试前的转发设置。</summary>
        private bool _forward;
        /// <summary>测试前的最低采集级别。</summary>
        private int _minimum;

        /// <summary>隔离测试产生的历史。</summary>
        [SetUp]
        public void Prepare()
        {
            _enabled = DebugLog.Enabled;
            _forward = DebugLog.ForwardToUnity;
            _minimum = DebugLog.CaptureMinLevel;
            DebugLog.Enabled = true;
            DebugLog.ForwardToUnity = false;
            DebugLog.CaptureMinLevel = 0;
            DebugLog.ClearHistory();
        }

        /// <summary>恢复原来的全局开关。</summary>
        [TearDown]
        public void Restore()
        {
            DebugLog.ClearHistory();
            DebugLog.Enabled = _enabled;
            DebugLog.ForwardToUnity = _forward;
            DebugLog.CaptureMinLevel = _minimum;
        }

        // 先前记录和待提交记录不能被当作任务开始后的干净历史。
        [Test]
        public void TaskCursorRequiresCleanStartAndDrainsInBatches()
        {
            DebugLog.Log("旧消息");
            Assert.Throws<System.InvalidOperationException>(() => new TaskLogCursor());
            DebugLog.FlushNow();
            var cursor = new TaskLogCursor();
            for (int i = 0; i < 257; i++)
                DebugLog.Log("新消息");
            Assert.AreEqual(TaskLogState.Pending, cursor.Drain(256, (_, _) => Assert.Fail()));
            DebugLog.FlushNow();
            long last = cursor.Baseline;
            Assert.AreEqual(TaskLogState.More, cursor.Drain(256, (id, row) =>
            {
                Assert.AreEqual(++last, id);
                Assert.AreEqual("新消息", row.Message);
            }));
            Assert.AreEqual(TaskLogState.Drained, cursor.Drain(256, (id, _) => Assert.AreEqual(last + 1, id)));
            Assert.AreEqual(257, cursor.Scanned);
        }

        // 相同容量压力下只有未消费的历史被覆盖才构成证据缺口。
        [Test]
        public void TaskCursorDistinguishesConsumedAndUnreadOverflow()
        {
            var slow = new TaskLogCursor();
            var live = new TaskLogCursor();
            int total = DebugLog.HistoryCapacity + 1;
            for (int i = 0; i < total; i++)
            {
                DebugLog.Log("连续采样");
                if ((i + 1) % 256 != 0 && i + 1 != total)
                    continue;
                DebugLog.FlushNow();
                Assert.AreEqual(TaskLogState.Drained, live.Drain(256, (_, _) => { }));
            }
            Assert.AreEqual(total, live.Scanned);
            Assert.AreEqual(TaskLogState.Gap, slow.Drain(256, (_, _) => { }));
        }

        // 采集覆盖下降和历史代次变化需要独立报错。
        [Test]
        public void TaskCursorDetectsCoverageChangeAndReset()
        {
            var cursor = new TaskLogCursor();
            DebugLog.CaptureMinLevel = 1;
            Assert.AreEqual(TaskLogState.CaptureChanged, cursor.Drain(1, (_, _) => { }));
            DebugLog.ClearHistory();
            Assert.AreEqual(TaskLogState.Reset, cursor.Drain(1, (_, _) => { }));
        }

        /// <summary>同帧同消息在追加日志后翻页仍各自独立。</summary>
        [Test]
        public void PagesUseFrozenBoundsAndUniqueIds()
        {
            DebugLog.Log("重复");
            DebugLog.Log("重复");
            DebugLog.FlushNow();
            var first = new TQAHistory();
            JObject page = first.Read("tdebug_query", new JObject { ["limit"] = 1 });
            DebugLog.Log("新增");
            DebugLog.FlushNow();
            var second = new TQAHistory();
            JObject next = second.Read("tdebug_query", new JObject { ["cursor"] = page["nextCursor"] });
            Assert.AreNotEqual((string)page["items"][0]["id"], (string)next["items"][0]["id"]);
            Assert.AreEqual(1, ((JArray)next["items"]).Count);
            JObject delta = second.Read("tdebug_query", new JObject { ["after"] = page["tailCursor"] });
            Assert.AreEqual("新增", (string)delta["items"][0]["message"]);
        }

        /// <summary>超过真实环形容量时应报告被覆盖的区间。</summary>
        [Test]
        public void RingOverflowReportsGapAndExpiredId()
        {
            string start = DebugLog.HistoryGeneration + ":0";
            DebugLog.Log("第一条");
            DebugLog.FlushNow();
            int capacity = DebugLog.HistoryCapacity;
            for (int i = 0; i < capacity; i++)
                DebugLog.Log("覆盖");
            DebugLog.FlushNow();
            var history = new TQAHistory();
            JObject page = history.Read("tdebug_query", new JObject { ["after"] = start });
            Assert.IsTrue((bool)page["gap"]);
            Assert.AreEqual(1, (long)page["missingTo"]);
            var error = Assert.Throws<TQAFault>(() => history.Read("tdebug_detail",
                new JObject { ["id"] = DebugLog.HistoryGeneration + ":1" }));
            Assert.AreEqual("LOG_EXPIRED", error.Code);
        }

        /// <summary>清空后旧游标必须失效，低于阈值的记录不占用序号。</summary>
        [Test]
        public void CaptureThresholdAndResetAreDistinct()
        {
            string old = DebugLog.HistoryGeneration + ":0";
            DebugLog.CaptureMinLevel = 3;
            DebugLog.Log("过滤")
                .SetLevel(1);
            DebugLog.Log("保留")
                .SetLevel(3);
            DebugLog.FlushNow();
            Assert.AreEqual(1, DebugLog.HistoryWritten);
            DebugLog.ClearHistory();
            var history = new TQAHistory();
            var error = Assert.Throws<TQAFault>(() => history.Read("tdebug_query", new JObject { ["after"] = old }));
            Assert.AreEqual("HISTORY_RESET", error.Code);
        }

        /// <summary>验证长消息的分页不会切断代理对，上下文不受查询标签限制。</summary>
        [Test]
        public void DetailPreservesUnicodeAndAdjacentLogs()
        {
            string message = new string('测', 8191) + "🌍完成";
            DebugLog.Log("上下文")
                .SetTag("其他");
            DebugLog.LogError(message)
                .SetTag("测试");
            DebugLog.FlushNow();
            var history = new TQAHistory();
            JObject result = history.Read("tdebug_summary", new JObject { ["tag"] = "测试" });
            Assert.AreEqual(1, (int)result["total"]);
            var args = new JObject { ["id"] = result["groups"][0]["firstId"] };
            JObject detail = history.Read("tdebug_detail", args);
            Assert.AreEqual("其他", (string)detail["context"][0]["tag"]);
            args["offset"] = detail["item"]["nextOffset"];
            JObject continuation = history.Read("tdebug_detail", args);
            Assert.AreEqual(message, (string)detail["item"]["message"] + (string)continuation["item"]["message"]);
        }

        /// <summary>拒绝伪造参数类型、错误分页上限以及空写请求。</summary>
        [Test]
        public void ToolValidationRejectsUnsafeArguments()
        {
            JObject args = TQATools.Target();
            args["expectInstanceId"] = "test";
            Assert.Throws<TQAFault>(() => TQATools.Validate("tdebug_set_runtime", args));
            args["enabled"] = "true";
            Assert.Throws<TQAFault>(() => TQATools.Validate("tdebug_set_runtime", args));
            args.Remove("enabled");
            args["limit"] = 101;
            Assert.Throws<TQAFault>(() => TQATools.Validate("tdebug_query", args));
        }
    }
}
