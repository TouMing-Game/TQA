using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TQA.Editor;

namespace TQA.Tests
{
    public sealed class DiscoveryTests
    {
        // 在不启动服务时也可独立验证请求结构。
        private static void Validate(string name, string json)
        {
            JObject args = JObject.Parse(json);
            args["expectProjectId"] = "project";
            args["expectInstanceId"] = "instance";
            TQATools.Validate(name, args);
        }

        // 插件独立安装时不读取工程文档，源码仓库中的两份发布文件须同步。
        [Test]
        public void ShippingSchemaMatchesDocumentation()
        {
            const string docs = "Docs/TQA/Tasks/Task.v1.schema.json";
            if (!File.Exists(docs))
                Assert.Ignore("独立安装没有 GoHome 开发文档");
            string path = UnityEditor.AssetDatabase.GUIDToAssetPath("d9874244fcb54328a9d560faa1a26fb9");
            var asset = UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEngine.TextAsset>(path);
            Assert.IsTrue(JToken.DeepEquals(JObject.Parse(File.ReadAllText(docs)), JObject.Parse(asset.text)));
        }

        // 所有本地引用必须能从工具输入根节点解析，规划中的动作不能出现在已发布清单中。
        [Test]
        public void SchemaIsSelfContained()
        {
            JObject schema = TaskCatalog.Snapshot();
            var actions = schema["$defs"]["action"]["oneOf"]
                .Select(item => (string)item["properties"]["type"]["const"])
                .Distinct();
            CollectionAssert.AreEquivalent(new[] { "tap", "press", "observe", "playClip" }, actions);
            foreach (string name in new[] { "tqa_task_validate", "tqa_task_create", "tqa_task_run" })
            {
                JToken tool = TQATools.Definitions.First(item => (string)item["name"] == name);
                var input = (JObject)tool["inputSchema"];
                Assert.IsTrue(JToken.DeepEquals(schema["$defs"], input["$defs"]));
                Assert.IsTrue(JToken.DeepEquals(schema["properties"], input["properties"]["spec"]["properties"]));
                foreach (JProperty property in input.Descendants().OfType<JProperty>())
                {
                    if (property.Name != "$ref")
                        continue;
                    string reference = (string)property.Value;
                    StringAssert.StartsWith("#/$defs/", reference);
                    Assert.NotNull(input["$defs"][reference.Substring(8)], reference);
                }
            }
            string guide = TQATools.Skill();
            foreach (string term in new[] { "section=signals", "section=examples", "section=schema",
                "section=environment", "consumedTriggers", "不要提前 acquire", "PRECONDITION_TIMEOUT" })
                StringAssert.Contains(term, guide);
        }

        // 项目未安装适配器时用同类型示例目标做编译检查，不依赖播放场景。
        [Test]
        public void AllTemplatesCompile()
        {
            using var speed = TaskTargets.Find("battle.preferredSpeed") == null
                ? TaskTargets.RegisterState("battle.preferredSpeed", () => 1f) : null;
            using var started = TaskTargets.Find("battle.started") == null
                ? TaskTargets.RegisterState("battle.started", () => false) : null;
            using var paused = TaskTargets.Find("battle.paused") == null
                ? TaskTargets.RegisterState("battle.paused", () => false) : null;
            using var label = TaskTargets.Find("battle.toggleLabel") == null
                ? TaskTargets.RegisterUi("battle.toggleLabel", () => null, () => "") : null;
            JObject[] examples = TaskCatalog.Templates();
            Assert.AreEqual(6, examples.Length);
            foreach (JObject example in examples)
            {
                TaskCompilation result = TaskCompiler.Compile((JObject)example["spec"], CapabilitySet.Logs);
                Assert.IsNotNull(result.Plan, example["id"] + " " + result.Issues);
            }
        }

        // 声明和入口都拒绝缺字段、互斥选择器、控制参数缺失及错误的嵌套类型。
        [TestCase("tqa_task_run", "{'requestId':'test'}")]
        [TestCase("tqa_task_validate", "{'spec':{},'taskId':'task','revision':1}")]
        [TestCase("tqa_task_get", "{'requestId':'test','runId':'run'}")]
        [TestCase("tqa_task_get", "{'runId':'run','revision':1}")]
        [TestCase("tqa_task_create", "{'spec':{},'taskId':'id','requestId':'test'}")]
        [TestCase("tqa_task_create", "{'spec':{},'baseRevision':1,'requestId':'test'}")]
        [TestCase("tqa_task_run", "{'spec':{},'requestId':''}")]
        [TestCase("tcontrol_layout", "{'action':'set','requestId':'x','lease':'y','revision':1}")]
        [TestCase("tcontrol_layout", "{'action':'set','requestId':'x','lease':'y','revision':1,'caps':[{}]}")]
        [TestCase("tcontrol_clip", "{'action':'trim','lease':'y','requestId':'x','startUs':0}")]
        [TestCase("tcontrol_session", "{'action':'renew','requestId':'x'}")]
        [TestCase("tcontrol_device", "{'action':'probe','lease':'y','requestId':'x'}")]
        [TestCase("tcontrol_play", "{'lease':'y','requestId':'x','clip':{'batches':[null]}}")]
        [TestCase("tcontrol_input", "{'requestId':'x','lease':'y','batch':{'axes':[0,0,0,0,-1,0]}}")]
        [TestCase("tcontrol_input", "{'requestId':'x','lease':'y','batch':{'gamepads':[{'id':2}]}}")]
        [TestCase("tcontrol_input", "{'requestId':'x','lease':'y','batch':{'gamepads':[{'id':5,'buttons':[]}]}}")]
        [TestCase("tcontrol_input", "{'requestId':'x','lease':'y','batch':{'gamepads':[{'id':3,'axes':[0,0,0,0,0,-1]}]}}")]
        [TestCase("tcontrol_input", "{'requestId':'x','lease':'y','batch':{'touches':[{'phase':'began'}]}}")]
        [TestCase("tdebug_query", "{'cursor':'old','after':'new'}")]
        [TestCase("tdebug_query", "{'order':'desc','after':'new'}")]
        public void RejectsIncompleteArguments(string name, string json)
        {
            var error = Assert.Throws<TQAFault>(() => Validate(name, json));
            Assert.AreEqual("INVALID_ARGUMENT", error.Code);
        }

        // 校验器保留任务编译诊断、只读简写、精确修订和长时间轴的合法路径。
        [TestCase("tqa_task_get", "{'taskId':'id','revision':1}")]
        [TestCase("tqa_task_validate", "{'spec':{}}")]
        [TestCase("tqa_task_create", "{'spec':{},'taskId':'id','baseRevision':1,'requestId':'x'}")]
        [TestCase("tcontrol_layout", "{}")]
        [TestCase("tcontrol_clip", "{'action':'get'}")]
        [TestCase("tcontrol_input", "{'requestId':'x','lease':'y','batch':{'axes':[-1,1,0,0,0,1]}}")]
        [TestCase("tcontrol_input", "{'requestId':'x','lease':'y','batch':{'buttons':['South'],'gamepads':[{'id':2,'buttons':['East']}]}}")]
        [TestCase("tcontrol_clip", "{'action':'trim','requestId':'x','lease':'y','startUs':0,'endUs':3600000000}")]
        public void AcceptsValidEnvelopes(string name, string json) => Validate(name, json);

        // 每种控制工具都应声明实际返回字段或一组明确的返回分支。
        [Test]
        public void ControlOutputsHaveFields()
        {
            foreach (JToken tool in TQATools.Definitions)
            {
                if (!((string)tool["name"]).StartsWith("tcontrol_", System.StringComparison.Ordinal))
                    continue;
                JToken output = tool["outputSchema"];
                Assert.IsTrue(output["properties"] != null || output["oneOf"] != null, (string)tool["name"]);
            }
        }
    }
}
