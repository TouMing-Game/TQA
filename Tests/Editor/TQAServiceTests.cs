using System.Collections;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using TControl;
using TQA.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace TQA.Tests
{
    public sealed class TQAServiceTests
    {
        // 在已显示的窗口中按控件实际位置点击，验证模板的命中范围。
        private static void Click(TQAWindow window, Button target)
        {
            var center = target.worldBound.center;
            Assert.Greater(target.worldBound.width, 0);
            window.SendEvent(new Event { type = EventType.MouseDown, button = 0, mousePosition = center });
            window.SendEvent(new Event { type = EventType.MouseUp, button = 0, mousePosition = center });
        }

        // 检查模板、工具注册和筛选显示使用同一份定义。
        [UnityTest]
        public IEnumerator WindowListsBothPlugins()
        {
            var window = ScriptableObject.CreateInstance<TQAWindow>();
            try
            {
                window.minSize = new Vector2(640, 470);
                window.ShowUtility();
                yield return null;
                var root = window.rootVisualElement;
                var search = root.Q<TextField>("search");
                var list = root.Q<ListView>("tools");
                Assert.NotNull(list.itemTemplate);
                Assert.AreEqual(16, list.itemsSource.Count);
                Click(window, root.Q<Button>("control-tools"));
                Assert.AreEqual(9, list.itemsSource.Count);
                search.value = "tdebug_";
                Assert.AreEqual(0, list.itemsSource.Count);
                Click(window, root.Q<Button>("debug-tools"));
                Assert.AreEqual(7, list.itemsSource.Count);
                Click(window, root.Q<Button>("all-tools"));
                search.value = "TControl_";
                Assert.AreEqual("9 / 16", root.Q<Label>("count").text);
                search.value = "tdebug_";
                Assert.AreEqual("7 / 16", root.Q<Label>("count").text);
                search.value = "no_such_tool";
                Assert.IsFalse(root.Q("empty").ClassListContains("hidden"));
                search.value = "tcontrol_session";
                yield return null;
                Assert.AreEqual(1, list.itemsSource.Count);
                var row = list.GetRootElementForIndex(0);
                Assert.AreEqual("TControl", row.Q<Label>("module").text);
                Assert.AreEqual("控制", row.Q<Label>("access").text);
                Assert.AreEqual("tcontrol_session", row.Q<Button>("example").userData);
                search.value = "tdebug_query";
                yield return null;
                row = list.GetRootElementForIndex(0);
                Assert.AreEqual("TDebug", row.Q<Label>("module").text);
                Assert.AreEqual("只读", row.Q<Label>("access").text);
                Assert.AreEqual("tdebug_query", row.Q<Button>("example").userData);
                string original = EditorGUIUtility.systemCopyBuffer;
                try
                {
                    Click(window, row.Q<Button>("example"));
                    var call = JObject.Parse(EditorGUIUtility.systemCopyBuffer);
                    Assert.AreEqual("tdebug_query", (string)call["name"]);
                }
                finally
                {
                    EditorGUIUtility.systemCopyBuffer = original;
                }
                Assert.NotNull(root.Q<Toggle>("allow"));
                Assert.NotNull(root.Q<IntegerField>("port"));
                Assert.NotNull(root.Q<Button>("mcp"));
            }
            finally
            {
                window.Close();
            }
        }

        // 按实际 HTTP 请求发送参数。
        private static Task<string> Post(WebClient client, string path, JObject body)
        {
            client.Headers[HttpRequestHeader.ContentType] = "application/json";
            return client.UploadStringTaskAsync(TQAServer.Url + path, body.ToString());
        }

        // 按操作重新生成目标，验证请求不会误投到旧的服务实例。
        private static JObject Acquire()
        {
            var args = TQATools.Target();
            args["action"] = "acquire";
            args["requestId"] = "open";
            return args;
        }

        // 从回环接口验证两类工具共用鉴权、实例和控制许可，结束后恢复偏好。
        [UnityTest]
        [Timeout(30000)]
        public IEnumerator Loopback()
        {
            if (TQAServer.Running)
                Assert.Ignore("保留现有服务和租约");
            string prefix = "TQA." + TQAServer.ProjectId + ".";
            bool hadPort = EditorPrefs.HasKey(prefix + "Port");
            bool hadProtection = EditorPrefs.HasKey(prefix + "Protected");
            bool protection = TQAServer.Protected;
            TControlWindow temporary = null;
            using var client = new WebClient { Encoding = Encoding.UTF8, Proxy = null };
            try
            {
                if (TControlWindow.Current == null)
                {
                    temporary = ScriptableObject.CreateInstance<TControlWindow>();
                    temporary.CreateGUI();
                }
                TQAServer.Start(TQAServer.Port, true);
                Assert.IsTrue(TQAServer.Running, TQAServer.Notice);
                var denied = client.DownloadStringTaskAsync(TQAServer.Url + "health");
                while (!denied.IsCompleted)
                {
                    yield return null;
                }
                var error = denied.Exception?.GetBaseException() as WebException;
                Assert.AreEqual(HttpStatusCode.Unauthorized, (error?.Response as HttpWebResponse)?.StatusCode);
                client.Headers[HttpRequestHeader.Authorization] = "Bearer " + SessionState.GetString(prefix + "Secret", "");
                var skills = client.DownloadStringTaskAsync(TQAServer.Url + "skills");
                while (!skills.IsCompleted)
                {
                    yield return null;
                }
                var manifest = JObject.Parse(skills.Result);
                Assert.IsFalse((bool)manifest["control"]);
                foreach (var example in ((JObject)manifest["examples"]).Properties())
                {
                    TQATools.Validate(example.Name, (JObject)example.Value);
                }
                var rpc = new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" };
                var tools = Post(client, "mcp", rpc);
                while (!tools.IsCompleted)
                {
                    yield return null;
                }
                var definitions = JObject.Parse(tools.Result)["result"]["tools"];
                Assert.IsTrue(JToken.DeepEquals(manifest["tools"], definitions));
                Assert.AreEqual(16, definitions.Count());
                var status = Post(client, "skill/tdebug_status", TQATools.Target());
                while (!status.IsCompleted)
                {
                    yield return null;
                }
                Assert.NotNull(JObject.Parse(status.Result)["data"]["tailCursor"]);
                rpc["method"] = "tools/call";
                rpc["params"] = new JObject { ["name"] = "tcontrol_layout", ["arguments"] = TQATools.Target() };
                var layout = Post(client, "mcp", rpc);
                while (!layout.IsCompleted)
                {
                    yield return null;
                }
                Assert.NotNull(JObject.Parse(layout.Result)["result"]["structuredContent"]["caps"]);
                var request = Acquire();
                var blocked = Assert.Throws<TQAFault>(() => TQATools.Execute("tcontrol_session", request));
                Assert.AreEqual("CONTROL_DISABLED", blocked.Code);
                TQAServer.Control = true;
                request["expectInstanceId"] = "stale";
                var stale = Assert.Throws<TQAFault>(() => TQATools.Execute("tcontrol_session", request));
                Assert.AreEqual("INSTANCE_MISMATCH", stale.Code);
                var session = Post(client, "skill/tcontrol_session", Acquire());
                while (!session.IsCompleted)
                {
                    yield return null;
                }
                var lease = JObject.Parse(session.Result)["data"]["lease"];
                Assert.NotNull(lease);
                var window = TControlWindow.Current;
                Assert.IsTrue(window.ExternalInput);
                TQAServer.Control = false;
                Assert.IsFalse(window.ExternalInput);
                TQAServer.Control = true;
                var stop = TQATools.Target();
                stop["requestId"] = "stop";
                stop["lease"] = lease;
                var revoked = Assert.Throws<TQAFault>(() => TQATools.Execute("tcontrol_stop", stop));
                Assert.AreEqual("INVALID_LEASE", revoked.Code);
                TQATools.Execute("tcontrol_session", Acquire());
                window.Stop();
                var state = (JObject)TQATools.Execute("tcontrol_status", TQATools.Target());
                Assert.IsFalse((bool)state["busy"]);
                TQATools.Execute("tcontrol_session", Acquire());
                TQAServer.Stop();
                Assert.IsFalse(window.ExternalInput);
            }
            finally
            {
                TQAServer.Stop();
                if (temporary != null)
                    Object.DestroyImmediate(temporary);
                if (!hadPort)
                    EditorPrefs.DeleteKey(prefix + "Port");
                if (hadProtection)
                {
                    EditorPrefs.SetBool(prefix + "Protected", protection);
                }
                else
                {
                    EditorPrefs.DeleteKey(prefix + "Protected");
                }
            }
        }
    }
}
