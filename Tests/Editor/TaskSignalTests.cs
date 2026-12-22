using System;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TQA.Editor;

namespace TQA.Tests
{
    public sealed class TaskSignalTests
    {
        // 模拟单个运行在不同帧重复取样。
        private TaskBefore _before;

        // 每个用例从独立的信号表开始。
        [SetUp]
        public void Prepare()
        {
            Signals.Clear();
            _before = new TaskBefore();
        }

        // 测试数据不应留在监视页。
        [TearDown]
        public void Cleanup() => Signals.Clear();

        // 用真实任务编译器生成条件，保留普通 UI 和状态的取样路径。
        private static StepPlan Compile(string json)
        {
            JObject spec = TaskCompilerTests.Spec();
            spec["steps"][0]["before"] = JObject.Parse(json);
            TaskCompilation compilation = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            Assert.IsNotNull(compilation.Plan, compilation.Issues.ToString());
            return compilation.Plan.Steps[0];
        }

        // 每次判断重新读取所有信号，取样与消费分开验证。
        private bool Evaluate(StepPlan step, JObject values = null) =>
            _before.Evaluate(step, rule => rule.Matches(rule.Target.Read()), values ?? new JObject(), new JArray());

        // 未定义、类型错误和显式 false 具有不同语义。
        [Test]
        public void MissingIsNotFalse()
        {
            StepPlan step = Compile("{'bool':{'name':'Ready','equals':false}}");
            var values = new JObject();
            Assert.IsFalse(Evaluate(step, values));
            Assert.AreEqual("SIGNAL_UNDEFINED", (string)values["bool:Ready"]["reason"]);
            Signals.SetBool("Ready", false);
            Assert.IsTrue(Evaluate(step));
            Signals.BeginRun();
            Assert.IsTrue(Evaluate(step));
            Signals.SetBool("Ready", true);
            Assert.IsFalse(Evaluate(step));
            Assert.IsFalse(Evaluate(Compile("{'trigger':'Ready'}"), values));
            Assert.AreEqual("SIGNAL_TYPE_MISMATCH", (string)values["trigger:Ready"]["reason"]);
            Assert.Throws<ArgumentException>(() => Signals.SetTrigger("Ready"));
        }

        // 上一轮触发必须失效，当前轮提前触发有效，重复触发合并且读取无副作用。
        [Test]
        public void EarlyTriggerSurvivesInspectionAndWaitsForAll()
        {
            Signals.SetTrigger("Start");
            Signals.BeginRun();
            Assert.IsFalse(Evaluate(Compile("{'trigger':'Start'}")));
            Signals.SetTrigger("Start");
            Signals.SetTrigger("Start");
            bool enabled = false;
            using var target = TaskTargets.RegisterState("tests.enabled", () => enabled);
            StepPlan step = Compile(@"{'all':[
                {'trigger':'Start'}, {'bool':{'name':'Ready','equals':true}},
                {'state':{'target':'tests.enabled','equals':true}}]}");
            Signals.SetBool("Ready", true);
            Assert.IsFalse(Evaluate(step));
            Assert.IsTrue((bool)TaskService.InspectSignals()[1]["pending"]);
            enabled = true;
            Assert.IsTrue(Evaluate(step));
            Assert.IsTrue(Evaluate(step));
            Signals.ResetTrigger("Start");
            Assert.IsFalse(Evaluate(step));
            Assert.IsNull(Signals.Find("Start").ConsumedFrame);
            Signals.SetTrigger("Start");
            Assert.IsTrue(Evaluate(step));
            var report = new JObject();
            _before.Consume(report);
            Assert.AreEqual("Start", (string)report["consumedTriggers"][0]);
            Assert.IsNotNull(Signals.Find("Start").ConsumedFrame);
            Assert.IsFalse(Evaluate(step));
            Assert.IsTrue(Signals.Find("Ready").Value);
        }

        // 多个分支命中时只消耗首个分支，持续状态排在最前时不消耗触发。
        [Test]
        public void AnySelectsFirstMatchAndAllConsumesTogether()
        {
            Signals.SetBool("Ready", true);
            Signals.SetTrigger("A");
            Signals.SetTrigger("B");
            StepPlan step = Compile(@"{'any':[
                {'bool':{'name':'Ready','equals':true}}, {'trigger':'B'}, {'trigger':'A'}]}");
            Assert.IsTrue(Evaluate(step));
            _before.Consume(new JObject());
            Assert.IsTrue(Signals.Find("B").Value);
            Signals.SetBool("Ready", false);
            Assert.IsTrue(Evaluate(step));
            _before.Consume(new JObject());
            Assert.IsTrue(Signals.Find("A").Value);
            Assert.IsFalse(Signals.Find("B").Value);
            Signals.SetTrigger("B");
            Assert.IsTrue(Evaluate(Compile("{'all':[{'trigger':'A'},{'trigger':'B'}]}")));
            _before.Consume(new JObject());
            Assert.IsFalse(Signals.Find("A").Value);
            Assert.IsFalse(Signals.Find("B").Value);
        }

        // 拒绝非法名称、隐式转换及在动作后复用前置信号。
        [TestCase("before", "{'trigger':'1bad'}")]
        [TestCase("before", "{'trigger':'A','bool':{'name':'B','equals':true}}")]
        [TestCase("before", "{'bool':{'name':'Ready','equals':'false'}}")]
        [TestCase("before", "{'bool':{'name':'Ready'}}")]
        [TestCase("qa", "{'trigger':'A'}")]
        [TestCase("qa", "{'all':[{'bool':{'name':'Ready','equals':true}}]}")]
        public void RejectsInvalidSignal(string field, string json)
        {
            JObject spec = TaskCompilerTests.Spec();
            spec["steps"][0][field] = JObject.Parse(json);
            Assert.IsNull(TaskCompiler.Compile(spec, CapabilitySet.Logs).Plan);
        }
    }
}
