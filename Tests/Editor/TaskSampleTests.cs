using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TQA.Editor;

namespace TQA.Tests
{
    public sealed class TaskSampleTests
    {
        // 状态 all 条件必须一起满足，旧帧的成功条件不能锁存。
        [Test]
        public void StatePredicatesAreSampledTogether()
        {
            int speed = 2;
            bool paused = false;
            using var speedRegistration = TaskTargets.RegisterState("tests.speed", () => speed);
            using var pausedRegistration = TaskTargets.RegisterState("tests.paused", () => paused);
            JObject spec = TaskCompilerTests.Spec();
            spec["steps"][0]["qa"] = JObject.Parse(@"{
                'all': [
                    { 'state': { 'target': 'tests.speed', 'equals': 2 } },
                    { 'state': { 'target': 'tests.paused', 'equals': true } }
                ]
            }");
            TaskCompilation compilation = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            var matcher = new TaskMatcher(compilation.Plan.Steps[0], 0);

            bool Sample(TaskSampleRule rule) => rule.Matches(rule.Target.Read());

            Assert.IsFalse(matcher.Satisfied(Sample));
            paused = true;
            speed = 1;
            Assert.IsFalse(matcher.Satisfied(Sample));
            speed = 2;
            Assert.IsTrue(matcher.Satisfied(Sample));
        }

        // 已登记的未挂载控件继续可发现，且不能满足 inactive。
        [Test]
        public void MissingUiDoesNotMatchInactive()
        {
            using var registration = TaskTargets.RegisterUi("tests.ui", () => null);
            var entry = TaskTargets.Find("tests.ui");
            var rule = new TaskSampleRule(entry, new JObject { ["active"] = false });
            Assert.AreEqual("TARGET_MISSING", entry.Read().Reason);
            Assert.IsFalse(rule.Matches(entry.Read()));
            Assert.Throws<System.ArgumentException>(() => TaskTargets.RegisterUi("tests.ui", () => null));
        }

        // 原生浮点数按注册精度比较，字符串不能隐式转换成数值。
        [Test]
        public void UsesRegisteredNumericPrecision()
        {
            using var registration = TaskTargets.RegisterState("tests.numeric", () => 0.1f);
            var entry = TaskTargets.Find("tests.numeric");
            var rule = new TaskSampleRule(entry, new JValue(0.1d));
            Assert.IsTrue(rule.Matches(entry.Read()));
            JObject spec = TaskCompilerTests.Spec();
            spec["steps"][0]["qa"] = JObject.Parse("{'state': {'target': 'tests.numeric', 'equals': '0.1'}}");
            Assert.IsNull(TaskCompiler.Compile(spec, CapabilitySet.Logs).Plan);
        }
    }
}
