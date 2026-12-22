using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TQA.Editor;

namespace TQA.Tests
{
    public sealed class TaskStoreTests
    {
        // 每次测试独享本机临时根目录。
        private string _root;

        // 生成测试专用且无需项目资产的存储位置。
        [SetUp]
        public void SetUp() => _root = Path.Combine(Path.GetTempPath(), "TQA-" + Guid.NewGuid().ToString("N"));

        // 清理本用例的存储位置。
        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }

        // 观察模式的基础阻碍和输入工作区阻碍必须分别报告。
        [Test]
        public void ReadinessSeparatesObservationAndInput()
        {
            var service = new TaskService(_root);
            var empty = new JObject();
            JObject caps = service.Execute("tqa_task_inspect", empty);
            JObject environment = service.Execute("tqa_task_inspect", new JObject { ["section"] = "environment" });
            Assert.IsFalse(caps["blockers"].Any(item => (string)item == "WINDOW_CLOSED"));
            bool missing = !(bool)environment["windowOpen"];
            Assert.AreEqual(missing, caps["inputBlockers"].Any(item => (string)item == "WINDOW_CLOSED"));
            Assert.AreEqual((bool)caps["ready"], (bool)environment["ready"]);
            JObject page = service.Execute("tqa_task_inspect",
                new JObject { ["section"] = "examples", ["offset"] = 1, ["limit"] = 2 });
            Assert.AreEqual(3, (int)page["nextOffset"]);
            Assert.AreEqual("press", (string)page["items"][0]["id"]);
        }

        // 验证旧修订与冻结片段在追加后保持不变。
        [Test]
        public void SavesImmutableRevisionsAndRejectsStaleEdits()
        {
            var store = new TaskStore(_root);
            JObject spec = TaskCompilerTests.Spec();
            var clips = new JObject { ["first"] = new JObject { ["name"] = "Snapshot" } };
            JObject first = store.SaveRevision(spec, clips);
            string id = (string)first["taskId"];

            spec["name"] = "Changed";
            clips["first"]["name"] = "New clip";
            JObject second = store.SaveRevision(spec, clips, id, 1);

            Assert.AreEqual(2, (int)second["revision"]);
            Assert.AreEqual("Changed", (string)store.ListTasks()[0]["name"]);
            Assert.AreEqual(2, (int)store.ListTasks()[0]["revision"]);
            JObject old = store.LoadRevision(id, 1);
            Assert.AreEqual("Smoke", (string)old["spec"]["name"]);
            Assert.AreEqual("Snapshot", (string)old["frozenClips"]["first"]["name"]);
            var stale = Assert.Throws<TQAFault>(() => store.SaveRevision(spec, clips, id, 1));
            Assert.AreEqual("STALE_REVISION", stale.Code);
        }

        // 历史记录与执行时的条件绑定，修改调用方数据不影响再次打开。
        [Test]
        public void HistoryRetainsOriginalSteps()
        {
            var store = new TaskStore(_root);
            string run = Guid.NewGuid().ToString("N");
            JObject definition = TaskStore.Temporary(TaskCompilerTests.Spec(), new JObject());
            store.BeginRun(run, new JObject(), definition);
            JArray steps = store.RunSteps(run);
            Assert.IsTrue(JToken.DeepEquals(definition["spec"]["steps"], steps));
            steps.Clear();
            Assert.IsNotEmpty(store.RunSteps(run));
        }

        // 受阻时展示前置采样，已投递或完成时展示业务结果。
        [Test]
        public void DetailsDistinguishPrerequisitesAndResults()
        {
            var row = new JObject { ["status"] = "Blocked", ["before"] = new JObject() };
            Assert.IsTrue(TaskDisplay.WaitingBefore(row));
            row["input"] = new JObject();
            Assert.IsFalse(TaskDisplay.WaitingBefore(row));
            row["status"] = "Passed";
            Assert.IsFalse(TaskDisplay.WaitingBefore(row));
            var rule = new JObject { ["target"] = "button", ["active"] = true, ["interactable"] = false };
            StringAssert.Contains("button.active = true", TaskDisplay.Values(rule));
            StringAssert.Contains("button.interactable = false", TaskDisplay.Values(rule));
            var observed = new JObject { ["button"] = new JObject { ["value"] = new JObject { ["active"] = false } } };
            Assert.AreEqual("button.active = false", TaskDisplay.Actual(observed));
            StringAssert.Contains("EXPECTATION_TIMEOUT", TaskDisplay.Reason("EXPECTATION_TIMEOUT"));
        }

        // 中断恢复具有幂等性，现有终态报告优先。
        [Test]
        public void RecoversMarkersAndPreservesExistingReports()
        {
            var store = new TaskStore(_root);
            string interrupted = Guid.NewGuid().ToString("N");
            string completed = Guid.NewGuid().ToString("N");
            var marker = new JObject { ["status"] = "Running" };
            var report = new JObject { ["status"] = "Passed" };
            var definition = TaskStore.Temporary(TaskCompilerTests.Spec(), new JObject());
            store.BeginRun(interrupted, marker, definition);
            store.BeginRun(completed, marker, definition);
            store.FinishRun(completed, report);

            store.Recover();
            store.Recover();

            Assert.AreEqual("INTERRUPTED", (string)store.LoadRun(interrupted)["reason"]);
            Assert.IsTrue(JToken.DeepEquals(report, store.LoadRun(completed)));
        }

        // 重试匹配规范化参数，原样返回回执并拒绝参数冲突。
        [Test]
        public void LedgerMatchesCanonicalRequestsBeforeAcceptance()
        {
            var ledger = new RequestLedger();
            JObject result = ledger.Execute("tqa_task_run", "retry", JObject.Parse("{'b': 2, 'a': 1}"),
                () => new JObject { ["runId"] = "id" }, _ => true);
            JObject retry = ledger.Execute("tqa_task_run", "retry", JObject.Parse("{'a': 1, 'b': 2}"),
                () => throw new InvalidOperationException("重复接收"), _ => true);

            Assert.IsTrue(JToken.DeepEquals(result, retry));
            Assert.AreEqual("id", ledger.FindRun("retry"));
            var conflict = Assert.Throws<TQAFault>(() => ledger.Execute(
                "tqa_task_run", "retry", JObject.Parse("{'a': '1', 'b': 2}"), () => null, _ => true));
            Assert.AreEqual("REQUEST_CONFLICT", conflict.Code);
            var expired = Assert.Throws<TQAFault>(() => ledger.Execute(
                "tqa_task_run", "retry", JObject.Parse("{'a': 1, 'b': 2}"), () => null, _ => false));
            Assert.AreEqual("RESULT_EXPIRED", expired.Code);
        }
    }
}
