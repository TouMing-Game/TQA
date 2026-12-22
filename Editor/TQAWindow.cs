using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TControl;
using TDebug.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace TQA.Editor
{
    /// <summary>统一配置本机服务，并展示当前 HTTP 与 MCP 共用的工具。</summary>
    internal sealed class TQAWindow : EditorWindow
    {
        // 主窗口模板的 GUID，用于兼容 Assets 和 Package Manager 安装路径。
        private const string WindowUxmlGuid = "fac51ee7e706cc746b010330b43339b3";
        // 窗口页签与标题栏共用本插件的图标，按 GUID 兼容不同安装位置。
        private const string WindowIconGuid = "b4cbc7dda12641dcada001b2b73b4d68";

        // 打开服务配置窗口，窗口关闭后监听状态保持不变。
        [MenuItem("Window/TQA")]
        internal static void Open()
        {
            var window = GetWindow<TQAWindow>();
            window.minSize = new Vector2(640, 470);
            window.Show();
        }

        // 在停靠页签首次可见前设置标题，后台恢复的窗口也能显示图标。
        private void OnEnable()
        {
            string iconPath = AssetDatabase.GUIDToAssetPath(WindowIconGuid);
            var icon = string.IsNullOrEmpty(iconPath) ? null : AssetDatabase.LoadAssetAtPath<Texture2D>(iconPath);
            titleContent = new GUIContent("TQA", icon);
        }

        // 绑定模板中的服务命令和偏好。
        internal void CreateGUI()
        {
            var root = rootVisualElement;
            root.Clear();
            string path = AssetDatabase.GUIDToAssetPath(WindowUxmlGuid);
            var template = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(path);
            template.CloneTree(root);
            if (titleContent.image is Texture2D icon)
            {
                rootVisualElement
                    .Q("suite-icon")
                    .style.backgroundImage = icon;
            }

            root.Q<Label>("project").text = TQAServer.Project;
            root.Q<Button>("debug").clicked += TDebugWindow.Open;
            root.Q<Button>("control").clicked += TControlWindow.Open;
            var port = root.Q<IntegerField>("port");
            var protect = root.Q<Toggle>("protect");
            var auto = root.Q<Toggle>("auto");
            var allow = root.Q<Toggle>("allow");
            var start = root.Q<Button>("start");
            var copy = root.Q<Button>("copy");
            var mcp = root.Q<Button>("mcp");
            var token = root.Q<Button>("token");
            var state = root.Q<Label>("state");
            var stateDot = root.Q("service-dot");
            var workspaceDot = root.Q("workspace-dot");
            var warningIcon = root.Q("warning-icon");
            var startLabel = root.Q<Label>("start-label");
            var notice = root.Q<Label>("notice");
            var warning = root.Q<Label>("warning");
            var url = root.Q<Label>("url");
            var workspace = root.Q<Label>("workspace");
            bool wasRunning = TQAServer.Running;
            port.value = TQAServer.Port;
            protect.value = TQAServer.Protected;
            auto.value = TQAServer.Auto;
            auto.RegisterValueChangedCallback(e => TQAServer.Auto = e.newValue);
            allow.RegisterValueChangedCallback(e =>
            {
                TQAServer.Control = e.newValue;
                Refresh();
            });
            start.clicked += () =>
            {
                if (TQAServer.Running)
                {
                    TQAServer.Stop();
                }
                else
                {
                    TQAServer.Start(port.value, protect.value);
                }
                Refresh();
            };
            copy.clicked += () => EditorGUIUtility.systemCopyBuffer = TQAServer.Url;
            mcp.clicked += () => EditorGUIUtility.systemCopyBuffer = TQAServer.Url + "mcp";
            token.clicked += TQAServer.CopyToken;

            // 同步重载恢复、控制授权和调用反馈，避免覆盖尚未提交的端口。
            void Refresh()
            {
                bool running = TQAServer.Running;
                state.text = running ? (TQAServer.Control ? "允许控制" : "只读运行") : "已停止";
                stateDot.EnableInClassList("online", running);
                startLabel.text = running ? "停止服务" : "启动服务";
                start.EnableInClassList("stop", running);
                if (running != wasRunning)
                {
                    wasRunning = running;
                    port.SetValueWithoutNotify(TQAServer.Port);
                    protect.SetValueWithoutNotify(TQAServer.Protected);
                }
                port.SetEnabled(!running);
                protect.SetEnabled(!running);
                allow.SetEnabled(running);
                allow.SetValueWithoutNotify(TQAServer.Control);
                copy.SetEnabled(running);
                mcp.SetEnabled(running);
                token.SetEnabled(running && TQAServer.Protected);
                url.text = $"http://127.0.0.1:{port.value}/";
                warning.text = protect.value ? "使用 Bearer 令牌连接，手动停止服务后令牌失效。" :
                    "未启用令牌。本机程序可读取日志、布局和片段，授权后还可控制输入。";
                warning.EnableInClassList("warn", !protect.value);
                warningIcon.EnableInClassList("hidden", protect.value);
                bool ready = TControlWindow.Current != null;
                workspaceDot.EnableInClassList("online", ready);
                workspace.text = ready ? "TControl 已就绪" : "TControl 未打开";
                notice.text = string.IsNullOrEmpty(TQAServer.Notice) ? "暂无调用" : TQAServer.Notice;
            }

            BindHints(root.Q("main"));
            BindTools(root);
            _ = new TaskPanel(root);
            Refresh();
            root.Q("main").schedule
                .Execute(Refresh)
                .Every(500);
        }

        // 在窗口内统一展示控件说明与截断正文，避免原生灰色提示覆盖其他控件。
        private static void BindHints(VisualElement main)
        {
            var hint = main.Q<Label>("hover-hint");
            VisualElement hovered = null;
            var pending = main.schedule
                .Execute(ShowHint);
            pending.Pause();

            // 等待布局稳定后读取最新内容，兼容列表复用和动态变化的按钮说明。
            void ShowHint()
            {
                var owner = hovered;
                while (owner != null && owner != main)
                {
                    if (!string.IsNullOrEmpty(owner.tooltip))
                        break;
                    if (owner is Label { isElided: true })
                        break;
                    owner = owner.parent;
                }
                if (owner == null)
                    return;
                if (owner == main)
                    return;
                if (owner.panel != main.panel)
                    return;

                hint.text = string.IsNullOrEmpty(owner.tooltip) ? ((Label)owner).text : owner.tooltip;
                Rect bounds = main.WorldToLocal(owner.worldBound);
                Rect area = main.contentRect;
                bool left = bounds.center.x <= area.center.x;
                bool above = bounds.center.y > area.center.y;
                hint.style.left = left ? Mathf.Max(8, bounds.xMin) : StyleKeyword.Auto;
                hint.style.right = left ? StyleKeyword.Auto : Mathf.Max(8, area.width - bounds.xMax);
                hint.style.top = above ? StyleKeyword.Auto : bounds.yMax + 6;
                hint.style.bottom = above ? area.height - bounds.yMin + 6 : StyleKeyword.Auto;
                hint.RemoveFromClassList("hidden");
            }

            // 点击、移出或滚动时同时撤销延迟显示和已显示的提示。
            void HideHint()
            {
                pending.Pause();
                hovered = null;
                hint.AddToClassList("hidden");
            }

            main.RegisterCallback<TooltipEvent>(evt => evt.StopImmediatePropagation(), TrickleDown.TrickleDown);
            main.RegisterCallback<PointerOverEvent>(evt =>
            {
                HideHint();
                hovered = evt.target as VisualElement;
                pending.ExecuteLater(400);
            }, TrickleDown.TrickleDown);
            main.RegisterCallback<PointerOutEvent>(_ => HideHint(), TrickleDown.TrickleDown);
            main.RegisterCallback<PointerDownEvent>(_ => HideHint(), TrickleDown.TrickleDown);
            main.RegisterCallback<WheelEvent>(_ => HideHint(), TrickleDown.TrickleDown);
            main.RegisterCallback<GeometryChangedEvent>(_ => HideHint());
        }

        // ListView 根据 UXML 中声明的行模板管理复用，数据源持续到窗口解绑。
        private static void BindTools(VisualElement root)
        {
            var list = root.Q<ListView>("tools");
            var search = root.Q<TextField>("search");
            var count = root.Q<Label>("count");
            var empty = root.Q<Label>("empty");
            var all = root.Q<Button>("all-tools");
            var debug = root.Q<Button>("debug-tools");
            var control = root.Q<Button>("control-tools");
            var task = root.Q<Button>("task-tools");
            var definitions = TQATools.Definitions;
            int debugCount = definitions.Count(tool => Module((string)tool["name"]) == "TDebug");
            int controlCount = definitions.Count(tool => Module((string)tool["name"]) == "TControl");
            all.text = $"全部  {definitions.Count}";
            debug.text = $"TDebug  {debugCount}";
            control.text = $"TControl  {controlCount}";
            task.text = $"任务工具  {definitions.Count - debugCount - controlCount}";
            var visible = new List<JToken>(definitions.Count);
            var selected = all;
            list.bindItem = (row, index) => BindRow(row, visible[index]);
            list.itemsSource = visible;

            // 分组与关键字同时生效，空结果隐藏 ListView 自带的英文提示。
            void Filter(Button group)
            {
                selected.EnableInClassList("selected", false);
                selected = group;
                selected.EnableInClassList("selected", true);
                string query = search.value.Trim();
                visible.Clear();
                foreach (JToken tool in definitions)
                {
                    string name = (string)tool["name"];
                    string module = Module(name);
                    if (group != all && (group == debug ? "TDebug" : group == control ? "TControl" : "任务") != module)
                        continue;
                    string description = (string)tool["description"];
                    // 名称或描述任意一项匹配即可显示，两项都不匹配才跳过。
                    if (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                        description.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }
                    visible.Add(tool);
                }
                count.text = $"{visible.Count} / {definitions.Count}";
                empty.EnableInClassList("hidden", visible.Count != 0);
                list.EnableInClassList("hidden", visible.Count == 0);
                list.RefreshItems();
                if (visible.Count > 0)
                    list.ScrollToItem(0);
            }

            all.clicked += () => Filter(all);
            debug.clicked += () => Filter(debug);
            control.clicked += () => Filter(control);
            task.clicked += () => Filter(task);
            search.RegisterValueChangedCallback(_ => Filter(selected));
            Filter(all);
        }

        // 以协议前缀识别三种工具分组。
        private static string Module(string name)
        {
            if (name.StartsWith("tdebug_", StringComparison.Ordinal))
                return "TDebug";
            if (name.StartsWith("tcontrol_", StringComparison.Ordinal))
                return "TControl";
            return "任务";
        }

        // 每次滚动或筛选都重新绑定标签和当前工具名，复制回调仅在首次绑定时注册。
        private static void BindRow(VisualElement row, JToken tool)
        {
            string name = (string)tool["name"];
            string group = Module(name);
            bool readOnly = (bool)tool["annotations"]["readOnlyHint"];
            bool mixed = name is "tcontrol_layout" or "tcontrol_clip";
            var module = row.Q<Label>("module");
            module.text = group;
            module.EnableInClassList("control", group == "TControl");
            row.Q<Label>("name").text = name;
            row.Q<Label>("description").text = (string)tool["description"];
            var access = row.Q<Label>("access");
            access.text = readOnly ? "只读" : mixed ? "读写" : "控制";
            access.EnableInClassList("write", !readOnly);
            var example = row.Q<Button>("example");
            if (example.userData == null)
                example.clicked += () => CopyExample((string)example.userData);
            example.userData = name;
        }

        // 点击时读取当前实例，避免复制服务重启前的目标标识。
        private static void CopyExample(string name)
        {
            var args = TQATools.Examples()[name];
            var call = new JObject { ["name"] = name, ["arguments"] = args };
            EditorGUIUtility.systemCopyBuffer = call.ToString(Formatting.Indented);
        }
    }
}
