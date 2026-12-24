using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TQA.Editor;

namespace TQA.Tests
{
    public sealed class TaskCompilerTests
    {
        // 返回包含最小观察步骤的独立定义。
        internal static JObject Spec() => JObject.Parse(@"{
            'version': 1, 'name': 'Smoke', 'timeoutMs': 4000,
            'steps': [{ 'id': 'first', 'action': { 'type': 'observe' },
                'qa': { 'noLog': { 'types': ['Error'] } }, 'observeMs': 500, 'timeoutMs': 3000 }]
        }");

        // 定义错误应指出原始字段位置，并阻止任何计划交给执行器。
        [Test]
        public void ReportsIndependentErrorsInOneCompilation()
        {
            JObject spec = Spec();
            var steps = (JArray)spec["steps"];
            JObject step = (JObject)steps[0].DeepClone();
            step["action"] = new JObject { ["type"] = "press", ["key"] = "UnknownInput" };
            step["script"] = "invalid";
            step.Remove("observeMs");
            steps.Add(step);

            TaskCompilation result = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            Assert.IsNull(result.Plan);
            CollectionAssert.IsSubsetOf(
                new[] { "steps[1].id", "steps[1].action.key", "steps[1].script", "steps[1].observeMs" },
                result.Issues.Select(issue => (string)issue["path"]).ToArray());
        }

        // 修改输入 JSON 不会改变编译后的计划或匹配条件。
        [Test]
        public void PlanDoesNotRetainMutableJson()
        {
            JObject spec = Spec();
            spec["steps"][0]["action"] = new JObject { ["type"] = "press", ["key"] = "Tab" };
            TaskCompilation result = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            CollectionAssert.IsEmpty(result.Issues);

            spec["steps"][0]["action"]["key"] = "Escape";
            var step = result.Plan.Steps[0];
            Assert.AreEqual("Tab", step.Action.Input);
            Assert.AreEqual(80, step.Action.DurationMs);
            Assert.AreEqual(TaskRuleKind.NoLog, step.Rule);
        }

        // 必需日志如果同时被 failOn 完全覆盖，编译时指出两处位置。
        [Test]
        public void RejectsRequiredLogsCoveredByFailOn()
        {
            JObject spec = Spec();
            spec["steps"][0]["qa"] = JObject.Parse("{'log': {'types': ['Error'], 'tag': 'Expected'}}");
            TaskCompilation result = TaskCompiler.Compile(spec, CapabilitySet.Logs);

            Assert.IsNull(result.Plan);
            Assert.AreEqual("steps[0].qa.log", (string)result.Issues[0]["path"]);
            StringAssert.Contains("failOn", (string)result.Issues[0]["message"]);
        }

        // 只操作 P2 的冻结片段是有效输入，释放 P1 不能代替释放 P2。
        [Test]
        public void FrozenClipRequiresEachPadToReturnToNeutral()
        {
            var spec = Spec();
            spec["steps"][0]["action"] = JObject.Parse("{'type':'playClip','source':'current'}");
            var compilation = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            CollectionAssert.IsEmpty(compilation.Issues);
            var frozen = JObject.Parse(@"{
                'first': { 'batches': [
                    {'gamepads':[{'id':2,'buttons':['East'],'axes':[0,0,0,0,0,1]}]},
                    {'tUs':100000,'buttons':[]}
                ]}
            }");
            var plan = compilation.Plan;
            Assert.Throws<TQAFault>(() => TaskClips.Prepare(plan, frozen));
            var release = frozen["first"]["batches"][1];
            release["gamepads"] = JArray.Parse("[{'id':2,'buttons':[]}]");
            Assert.Throws<TQAFault>(() => TaskClips.Prepare(plan, frozen));
            release["gamepads"][0]["axes"] = JArray.Parse("[0,0,0,0,0,0]");
            var clips = TaskClips.Prepare(plan, frozen);
            Assert.AreEqual(2, clips[0].Batches.Count);
        }

        // 不接受布尔、字符串或非有限坐标。
        [TestCase("true")]
        [TestCase("'0.5'")]
        [TestCase("NaN")]
        [TestCase("Infinity")]
        [TestCase("1.1")]
        public void RejectsInvalidCoordinates(string x)
        {
            JObject spec = Spec();
            spec["steps"][0]["action"] = JObject.Parse("{ 'type': 'tap', 'x': " + x + ", 'y': 0.5 }");
            TaskCompilation result = TaskCompiler.Compile(spec, CapabilitySet.Logs);
            Assert.IsNull(result.Plan);
            Assert.AreEqual("steps[0].action.x", (string)result.Issues[0]["path"]);
        }
    }
}
