using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TDebug;
using TQA.Editor;
using UnityEngine;

namespace TQA.Tests
{
    public sealed class TaskLogTests
    {
        // 同一条记录只能推进一个位置，边界前和重复序号不计入。
        [Test]
        public void SequenceConsumesEachPositionOnce()
        {
            JObject spec = TaskCompilerTests.Spec();
            spec["steps"][0]["qa"] = JObject.Parse(@"{
                'sequence': [
                    { 'log': { 'messageEquals': 'Ready' } },
                    { 'log': { 'messageContains': 'Ready' } }
                ]
            }");
            TaskCompilation compilation = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            var matcher = new TaskMatcher(compilation.Plan.Steps[0], 100);
            var row = new LoggerSnapshot("Ready", LogType.Log, 0, "", null, 1, 0, default);

            Assert.IsFalse(matcher.Accept(100, row));
            Assert.IsTrue(matcher.Accept(101, row));
            Assert.IsFalse(matcher.Accept(101, row));
            Assert.IsFalse(matcher.Satisfied());
            Assert.IsTrue(matcher.Accept(102, row));
            Assert.IsTrue(matcher.Satisfied());
        }

        // noLog 只接受动作边界以后的反例，且保留首条反例。
        [Test]
        public void NoLogLatchesFirstForbiddenEvent()
        {
            TaskCompilation compilation = TaskCompiler.Compile(TaskCompilerTests.Spec(), CapabilitySet.Logs);
            var matcher = new TaskMatcher(compilation.Plan.Steps[0], 100);
            var row = new LoggerSnapshot("Error", LogType.Error, 0, "", null, 1, 0, default);
            Assert.IsFalse(matcher.Accept(100, row));
            Assert.IsTrue(matcher.Satisfied());
            Assert.IsTrue(matcher.Accept(101, row));
            Assert.IsFalse(matcher.Accept(102, row));
            Assert.IsFalse(matcher.Satisfied());
            Assert.AreEqual(101L, matcher.Forbidden);
        }

        // 连续观察时间在状态回退时重新计算，积压排空前不可通过。
        [Test]
        public void ObservationRestartsAndWaitsForDrain()
        {
            var window = new ObservationWindow();
            Assert.IsFalse(window.Ready(0, 200, false, true, true));
            Assert.IsFalse(window.Ready(300, 200, true, true, true));
            Assert.IsFalse(window.Ready(499, 200, true, false, true));
            Assert.IsFalse(window.Ready(510, 200, true, true, true));
            Assert.IsFalse(window.Ready(709, 200, true, true, true));
            Assert.IsFalse(window.Ready(710, 200, true, true, false));
            Assert.IsTrue(window.Ready(711, 200, true, true, true));
        }
    }
}
