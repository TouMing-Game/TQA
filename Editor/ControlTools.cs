using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TControl;
using UnityEditor;
using UnityEngine;

namespace TQA.Editor
{
    internal static partial class TQATools
    {
        // 注册与窗口共用的输入、编辑、回放和录制命令。
        private static void RegisterControl(JArray tools)
        {
            // 只读调用无需租约，写入的条件参数由主线程根据 action 再检查。
            static JObject WriteFields()
            {
                return new JObject { ["requestId"] = Text(), ["lease"] = Text() };
            }

            Add(tools, "status", "读取控制窗口、输入、触点、录制和租约状态。", new JObject(), control: true);
            Add(tools, "result", "查看最近一次执行的进度和输入回执。", new JObject(), control: true);
            var session = WriteFields();
            session["action"] = Choice("acquire", "renew", "release");
            Add(tools, "session", "申请、续期或释放 30 秒独占租约。acquire 只需目标、action 和 requestId。",
                session, true, true);
            var input = WriteFields();
            input["batch"] = BatchSchema();
            Add(tools, "input", "提交 batch。gamepads 按 id 同步更新 P1～P4，顶层 buttons、axes 对应 P1。省略保持。",
                input, true, true);
            var layout = WriteFields();
            layout["action"] = Choice("get", "set", "reset");
            layout["revision"] = Integer(0);
            layout["caps"] = CapsSchema();
            Add(tools, "layout", "读取布局。set 传完整 caps，set 和 reset 均要求最新 revision。",
                layout, true, true);
            var clip = WriteFields();
            clip["action"] = Choice("get", "set", "validate", "trim", "linear", "record", "end");
            clip["clip"] = ClipSchema();
            clip["startUs"] = Microseconds();
            clip["endUs"] = Microseconds();
            clip["id"] = Integer();
            clip["live"] = BooleanField();
            clip["rotation"] = Integer(0, 3);
            clip["area"] = Items(Unit(), 4, 4);
            Add(tools, "clip", "读取、替换、校验或录制片段。trim 传起止微秒，linear 传触点 id。",
                clip, true, true);
            var device = WriteFields();
            device["action"] = Choice("list", "probe", "match", "restore", "record", "end");
            device["serial"] = Text();
            device["live"] = BooleanField();
            device["rotation"] = Integer(0, 3);
            device["area"] = clip["area"];
            Add(tools, "device", "枚举或探测 ADB 设备、匹配或恢复画幅、开始或结束录制。",
                device, true, true);
            var play = WriteFields();
            play["clip"] = ClipSchema();
            play["speed"] = new JObject { ["type"] = "number", ["minimum"] = 0.1, ["maximum"] = 8 };
            play["loop"] = BooleanField();
            Add(tools, "play", "回放当前或指定片段，可设置倍速和循环。", play, true, true);
            Add(tools, "stop", "急停并释放当前租约及所有输入。", WriteFields(), true, true);
        }
    }

    // 主线程管理独占控制，所有设备和布局状态均由 TControl 持有。
    internal static class ControlTools
    {
        // 当前租约内已成功执行的请求回执。
        private static readonly Dictionary<string, JObject> Results = new();
        // 申请租约时对应的工作区。
        private static TControlWindow _owner;
        // 当前控制权凭据，仅通过申请结果返回。
        private static string _lease;
        // 按编辑器启动时间计的过期秒数。
        private static double _expires;

        // 关闭窗口、本地急停、失焦或到期后旧凭据不再有效。
        internal static void CheckLease()
        {
            if (_lease == null)
                return;
            // 只在原窗口仍持有外部输入且尚未超时时继续使用租约，其他情况统一释放。
            if (_owner != null && _owner == TControlWindow.Current && _owner.ExternalInput &&
                EditorApplication.timeSinceStartup < _expires)
            {
                return;
            }
            Release();
        }

        // 仅释放本服务持有的输入，不打断用户自己的回放。
        internal static void Release()
        {
            var window = _owner;
            _owner = null;
            _lease = null;
            Results.Clear();
            if (window != null && window.ExternalInput)
                window.Stop();
        }

        // 在工作区空闲且已授权时授予本次控制租约。
        internal static string Acquire(TControlWindow window)
        {
            CheckLease();
            if (!TQAServer.Control)
                throw new TQAFault("CONTROL_DISABLED", "请在 TQA 窗口开启控制权限", 403);
            if (window == null)
                throw new TQAFault("WINDOW_CLOSED", "请先打开 Window/TControl", 409);
            if (_lease != null || window.InputDriver.Active || window.Phone.Recording)
                throw new TQAFault("BUSY", "控制权已占用", 409);

            _owner = window;
            window.ExternalInput = true;
            _lease = Guid.NewGuid().ToString("N");
            _expires = EditorApplication.timeSinceStartup + 30;
            return _lease;
        }

        // 验证该租约仍属于当前控制者。
        internal static bool Owns(string lease)
        {
            CheckLease();
            return lease != null && _lease == lease;
        }

        // 虚拟设备输入更新中的只读租约检查，不重入窗口 Stop。
        internal static bool Live(string lease, double now)
        {
            // 租约标识、所属窗口和到期时间都需保持有效才允许实际投递。
            return lease != null && lease == _lease && _owner != null && _owner == TControlWindow.Current
                && _owner.ExternalInput && now < _expires;
        }

        // 仅续期仍有效的租约。
        internal static bool Renew(string lease)
        {
            if (!Owns(lease))
                return false;
            _expires = EditorApplication.timeSinceStartup + 30;
            return true;
        }

        // 只释放调用者持有的租约。
        internal static void Release(string lease)
        {
            if (lease != null && _lease == lease)
                Release();
        }

        // 使用 TControl 本身的驼峰命名和片段序列化契约。
        private static JObject Snapshot(object value) => JObject.Parse(Files.Json(value));

        // 先处理无副作用查询，再按执行时权限、租约和请求标识检查写入。
        internal static JObject Execute(string name, JObject args)
        {
            CheckLease();
            var window = TControlWindow.Current;
            if (window == null)
            {
                if (name == "tcontrol_status")
                    return Snapshot(new { windowOpen = false, allowed = TQAServer.Control, busy = false });
                throw new TQAFault("WINDOW_CLOSED", "请先打开 Window/TControl", 409);
            }
            var driver = window.InputDriver;
            var phone = window.Phone;
            string action = (string)args["action"] ?? "get";
            switch (name)
            {
                case "tcontrol_status":
                    return Snapshot(new
                    {
                        windowOpen = true, allowed = TQAServer.Control, busy = _lease != null,
                        driver.Active, driver.Keys, driver.Buttons, driver.Axes, driver.Gamepads,
                        driver.Fingers, phone.Recording,
                        width = Screen.width, height = Screen.height, phone.Node, phone.W, phone.H, phone.Capacity
                    });
                case "tcontrol_result":
                    return Snapshot(new { driver.Run, driver.Result, driver.Index, driver.Receipts });
                case "tcontrol_layout" when action == "get":
                    return Snapshot(new { window.Revision, window.Caps });
                case "tcontrol_clip" when action == "get":
                    return Snapshot(window.CurrentClip);
            }

            if (!TQAServer.Control)
                throw new TQAFault("CONTROL_DISABLED", "请在 TQA 窗口开启控制权限", 403);
            string request = (string)args["requestId"];
            if (string.IsNullOrWhiteSpace(request))
                throw new TQAFault("INVALID_ARGUMENT", "写入需提供唯一 requestId");
            if (name == "tcontrol_session" && action == "acquire")
            {
                string lease = Acquire(window);
                return Snapshot(new { lease, seconds = 30 });
            }
            if (_lease == null || (string)args["lease"] != _lease)
                throw new TQAFault("INVALID_LEASE", "租约无效或已过期", 403);
            // 即使误用了之前的请求 ID，急停也必须优先于回执缓存。
            if (name == "tcontrol_stop" || action == "release")
            {
                Release();
                return Snapshot(new { accepted = true });
            }
            if (Results.TryGetValue(request, out var cached))
                return cached;
            try
            {
                Write(window, name, action, args);
                var reply = Snapshot(new
                {
                    accepted = true, driver.Run, window.Revision, phone.W, phone.H, phone.Node,
                    devices = action == "list" ? Android.Devices() : null
                });
                Renew((string)args["lease"]);
                if (Results.Count >= 4096)
                    Results.Clear();
                Results[request] = reply;
                return reply;
            }
            catch (JsonException)
            {
                throw new TQAFault("INVALID_ARGUMENT", "请检查布局、输入批次或片段格式");
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException
                or System.IO.InvalidDataException or System.IO.IOException or TimeoutException)
            {
                throw new TQAFault("CONTROL_FAILED", error.Message);
            }
        }

        // 按操作检查条件必填字段。
        private static JToken Require(JObject args, string key) =>
            args[key] ?? throw new TQAFault("INVALID_ARGUMENT", "缺少参数 " + key);

        // 只调用控制器已提供的操作，共用本地格式校验、撤销和持久化逻辑。
        private static void Write(TControlWindow window, string name, string action, JObject args)
        {
            var driver = window.InputDriver;
            var phone = window.Phone;
            var current = window.CurrentClip;
            switch (name)
            {
                case "tcontrol_session" when action == "renew":
                    return;
                case "tcontrol_input":
                    driver.Send(Files.Read<Batch>(Require(args, "batch").ToString()));
                    return;
                case "tcontrol_layout":
                    if ((int?)args["revision"] != window.Revision)
                        throw new TQAFault("STALE_LAYOUT", "布局已变化，请重新读取 revision", 409);
                    var caps = action == "reset" ? TControlWindow.DefaultLayout() :
                        Files.Layout(Require(args, "caps").ToString());
                    window.Replace(caps);
                    // 替换布局时窗口会清空输入，完成后继续由原会话持有。
                    window.ExternalInput = true;
                    return;
                case "tcontrol_play":
                    var clip = args["clip"] == null ? current : Files.Read<Clip>(args["clip"].ToString());
                    driver.Play(clip, (float?)args["speed"] ?? 1, (bool?)args["loop"] ?? false);
                    return;
                case "tcontrol_clip":
                case "tcontrol_device":
                    switch (action)
                    {
                        case "set":
                            window.SetClip(Require(args, "clip").ToString());
                            return;
                        case "trim":
                            var trimmed = current.Trim((long)Require(args, "startUs"), (long)Require(args, "endUs"));
                            window.SetClip(Files.Json(trimmed));
                            return;
                        case "linear":
                            window.SetClip(Files.Json(current.Interpolate((int)Require(args, "id"))));
                            return;
                        case "validate":
                            var candidate = Files.Read<Clip>(Require(args, "clip").ToString());
                            candidate.Check();
                            return;
                        case "list":
                            return;
                        case "probe":
                            phone.Probe((string)Require(args, "serial"));
                            return;
                        case "match":
                        case "restore":
                            phone.MatchView(action == "restore");
                            return;
                        case "record":
                            var area = args["area"]?.ToObject<float[]>() ?? new float[] { 0, 0, 1, 1 };
                            if (area.Length != 4)
                                throw new TQAFault("INVALID_ARGUMENT", "area 需要 x、y、宽和高");
                            phone.Begin(current, (bool?)args["live"] ?? false, (int?)args["rotation"] ?? phone.Rotation,
                                new Rect(area[0], area[1], area[2], area[3]));
                            return;
                        case "end":
                            phone.End(current);
                            driver.Stop();
                            return;
                    }
                    break;
            }
            throw new TQAFault("INVALID_ARGUMENT", "请检查 action 和工具名");
        }
    }
}
