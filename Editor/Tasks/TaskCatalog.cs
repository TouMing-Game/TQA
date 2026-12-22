using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace TQA.Editor
{
    // 随插件发布的数据。首次加载在主线程完成，后台请求只读取已构建的快照。
    internal static class TaskCatalog
    {
        // 文档涵盖后续阶段，服务只声明本版本可编译的动作。
        internal static readonly string[] Actions = { "observe", "press", "tap", "playClip" };
        // 独立任务文档，所有引用相对于该文档根节点。
        private static readonly JObject Schema = PublishedSchema();
        // 完整的示例和运行前提，分页返回时不共享可变节点。
        private static readonly JArray Examples = JArray.Parse(Load("d82daec0ecee4a109853ba7402b16a0c"));

        // 从 Assets 或 Package Manager 安装的同一份插件资源读取文本。
        private static string Load(string guid)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            var asset = AssetDatabase.LoadAssetAtPath<TextAsset>(path);
            if (asset == null)
                throw new InvalidOperationException("缺少 TQA 任务定义资源 " + guid);
            return asset.text;
        }

        // 按能力白名单裁剪规划中的动作，保留 press 的键盘和手柄分支。
        private static JObject PublishedSchema()
        {
            JObject schema = JObject.Parse(Load("d9874244fcb54328a9d560faa1a26fb9"));
            schema["description"] = "当前 TQA 支持的任务结构。用 tqa_task_validate 检查目标、时限和环境。";
            var actions = (JArray)schema["$defs"]["action"]["oneOf"];
            for (int i = actions.Count - 1; i >= 0; i--)
            {
                if (!Actions.Contains((string)actions[i]["properties"]["type"]["const"]))
                    actions.RemoveAt(i);
            }
            return schema;
        }

        // 单独查询时保留完整文档，调用方可直接校验 spec。
        internal static JObject Snapshot() => (JObject)Schema.DeepClone();

        // 嵌入工具参数时将定义提升到输入根级，保证 #/$defs 引用仍然有效。
        internal static void Attach(JObject input)
        {
            JObject spec = Snapshot();
            input["$schema"] = spec["$schema"];
            input["$defs"] = spec["$defs"];
            spec.Remove("$schema");
            spec.Remove("$defs");
            input["properties"]["spec"] = spec;
        }

        // 返回独立副本，避免将静态节点挂入并发响应。
        internal static JObject[] Templates() => Examples
            .Select(item => (JObject)item.DeepClone())
            .ToArray();

        // 复制不依赖任何项目目标的观察示例。
        internal static JToken Observe() => Examples[0]["spec"].DeepClone();
    }
}
