using Newtonsoft.Json.Linq;
using TControl;

namespace TQA.Editor
{
    internal static partial class TQATools
    {
        // 选择器、成对参数和控制操作共用的必填声明。
        private static JObject RequireFields(params string[] names) => new JObject { ["required"] = new JArray(names) };

        // 按实际序列化字段约束嵌套对象，拒绝未知键。
        private static JObject ObjectSchema(JObject properties, params string[] required) => new JObject
        {
            ["type"] = "object", ["properties"] = properties,
            ["required"] = new JArray(required), ["additionalProperties"] = false
        };

        // 声明有明确元素类型的数组，固定长度时上下限相同。
        private static JObject Items(JObject item, int min = 0, int? max = null)
        {
            var schema = new JObject { ["type"] = "array", ["items"] = item, ["minItems"] = min };
            if (max.HasValue)
                schema["maxItems"] = max.Value;
            return schema;
        }

        // 归一化触点的原点位于画幅左上角。
        private static JObject Unit() => new JObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 };

        // 微秒时间允许到一小时，超过有符号 32 位范围。
        private static JObject Microseconds() => new JObject
        {
            ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 3600000000L
        };

        // 触点的归一化位置与生命周期由控制器复核。
        private static JObject ContactSchema() => ObjectSchema(new JObject
        {
            ["id"] = Integer(1), ["phase"] = Choice("began", "moved", "ended", "canceled"),
            ["x"] = Unit(), ["y"] = Unit()
        }, "id", "phase", "x", "y");

        // 前四轴为摇杆，后两轴为扳机。
        private static JObject AxesSchema()
        {
            var stick = new JObject { ["type"] = "number", ["minimum"] = -1, ["maximum"] = 1 };
            var axes = Items(stick, 6, 6);
            axes["prefixItems"] = new JArray(stick, stick, stick, stick, Unit(), Unit());
            axes["description"] = "左 X、左 Y、右 X、右 Y 各 -1～1，LT、RT 各 0～1。";
            return axes;
        }

        // 旧版顶层字段与各手柄条目共用按键契约。
        private static JObject ButtonsSchema() => Items(new JObject
        {
            ["type"] = "string", ["description"] = "GamepadButton 枚举名，如 South"
        });

        // 每个编号在同一批次最多出现一次，顶层 buttons 或 axes 已占用 P1。
        private static JObject GamepadsSchema()
        {
            var pad = ObjectSchema(new JObject
            {
                ["id"] = Integer(1, PadInput.MaxCount), ["buttons"] = ButtonsSchema(), ["axes"] = AxesSchema()
            }, "id");
            pad["anyOf"] = new JArray(RequireFields("buttons"), RequireFields("axes"));
            var pads = Items(pad, 0, PadInput.MaxCount);
            pads["description"] = "按编号更新手柄，省略的字段保持。编号不能重复，顶层 buttons 或 axes 对应 P1。";
            return pads;
        }

        // 实时输入和回放时间线使用同一批次格式。
        private static JObject BatchSchema() => ObjectSchema(new JObject
        {
            ["tUs"] = Microseconds(),
            ["keys"] = Items(new JObject { ["type"] = "string", ["description"] = "Unity Key 枚举名，如 Space" }),
            ["buttons"] = ButtonsSchema(), ["axes"] = AxesSchema(), ["gamepads"] = GamepadsSchema(),
            ["touches"] = Items(ContactSchema())
        });

        // 新建片段可省略版本，读取当前工作区时允许尚无批次。
        private static JObject ClipSchema(bool reading = false) => ObjectSchema(new JObject
        {
            ["version"] = Integer(1, 1), ["name"] = new JObject { ["type"] = "string" },
            ["sourceSize"] = Items(Integer(1), 2, 2),
            ["batches"] = Items(BatchSchema(), reading ? 0 : 1, 100000)
        }, "batches");

        // 键帽尺寸与间隔采用 TControl.Layout 的下限。
        private static JObject CapsSchema() => Items(ObjectSchema(new JObject
        {
            ["id"] = new JObject { ["type"] = "string", ["minLength"] = 1 },
            ["label"] = new JObject { ["type"] = "string" },
            ["keys"] = new JObject { ["type"] = "string", ["minLength"] = 1, ["description"] = "用 + 连接 Key 枚举名" },
            ["mode"] = Choice("Hold", "Tap", "Toggle", "Repeat"),
            ["x"] = new JObject { ["type"] = "number" }, ["y"] = new JObject { ["type"] = "number" },
            ["w"] = new JObject { ["type"] = "number", ["minimum"] = 0.5 },
            ["h"] = new JObject { ["type"] = "number", ["minimum"] = 0.5 },
            ["pressMs"] = Integer(1), ["gapMs"] = Integer(1)
        }, "keys"), 0, 512);

        // 只有明确选择写操作时才增加必填项，省略 action 仍能读取布局和片段。
        private static JObject WhenAction(string actions, params string[] required) => new JObject
        {
            ["if"] = new JObject
            {
                ["required"] = new JArray("action"),
                ["properties"] = new JObject { ["action"] = Choice(actions.Split(' ')) }
            },
            ["then"] = RequireFields(required)
        };

        // 同一份约束供客户端发现和服务端校验。
        private static void ControlRequirements(string name, JObject input)
        {
            input["$schema"] = "https://json-schema.org/draft/2020-12/schema";
            switch (name)
            {
                case "session":
                    input["allOf"] = new JArray(WhenAction("renew release", "lease"));
                    break;
                case "layout":
                    input["allOf"] = new JArray(WhenAction("set reset", "requestId", "lease", "revision"),
                        WhenAction("set", "caps"));
                    break;
                case "clip":
                    input["allOf"] = new JArray(
                        WhenAction("set validate trim linear record end", "requestId", "lease"),
                        WhenAction("set validate", "clip"), WhenAction("trim", "startUs", "endUs"),
                        WhenAction("linear", "id"));
                    break;
                case "device":
                    input["allOf"] = new JArray(WhenAction("probe", "serial"));
                    break;
            }
        }

        // 多种读写回执均使用对象根节点，供只解析工具清单的客户端识别。
        private static JObject Alternatives(params JObject[] shapes) => new JObject
        {
            ["type"] = "object", ["oneOf"] = new JArray(shapes)
        };

        // 返回模型与控制器快照的驼峰字段一致，可空成员可能因序列化设置而省略。
        private static JObject ControlOutput(string name)
        {
            var write = ResultShape("accepted:boolean revision:integer w:integer h:integer");
            var fields = (JObject)write["properties"];
            fields["run"] = Text();
            fields["node"] = Text();
            switch (name)
            {
                case "status":
                    var status = ResultShape("windowOpen:boolean allowed:boolean busy:boolean");
                    var properties = (JObject)status["properties"];
                    properties["active"] = BooleanField();
                    properties["recording"] = BooleanField();
                    properties["node"] = Text();
                    properties["keys"] = Items(Text());
                    properties["buttons"] = Items(Text());
                    properties["axes"] = AxesSchema();
                    properties["gamepads"] = GamepadsSchema();
                    properties["fingers"] = new JObject { ["type"] = "object", ["additionalProperties"] = ContactSchema() };
                    foreach (string size in new[] { "width", "height", "w", "h", "capacity" })
                        properties[size] = Integer(0);
                    return status;
                case "result":
                    var result = ResultShape("result:string index:integer receipts:array");
                    result["properties"]["run"] = Text();
                    var receipt = ResultShape("index:integer frame:integer tUs:integer matched:boolean elapsedUs:integer");
                    receipt["properties"]["contacts"] = Items(Integer());
                    result["properties"]["receipts"] = Items(receipt, 0, 128);
                    return result;
                case "session":
                    return Alternatives(ResultShape("lease:string seconds:integer"), ResultShape("accepted:boolean"));
                case "stop":
                    return ResultShape("accepted:boolean");
                case "clip":
                    return Alternatives(ClipSchema(true), write);
                case "layout":
                    var layout = ResultShape("revision:integer caps:array");
                    layout["properties"]["caps"] = CapsSchema();
                    return Alternatives(layout, write);
                case "device":
                    fields["devices"] = new JObject { ["type"] = "string" };
                    return write;
                default:
                    return write;
            }
        }
    }
}
