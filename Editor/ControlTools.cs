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

            var number = new JObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 };
            var item = new JObject { ["type"] = "object" };
            Add(tools, "status", "读取控制窗口、输入、触点、录制和租约状态。", new JObject(), control: true);
            Add(tools, "result", "查看最近一次执行的进度和输入回执。", new JObject(), control: true);
            var session = WriteFields();
            session["action"] = Choice("acquire", "renew", "release");
            Add(tools, "session", "申请、续期或释放 30 秒独占租约。acquire 只需目标、action 和 requestId。",
                session, true, true);
            var input = WriteFields();
            input["batch"] = item;
            Add(tools, "input", "提交 batch。keys、buttons、axes、touches 按数组覆盖，省略保持。",
                input, true, true);
            var layout = WriteFields();
            layout["action"] = Choice("get", "set", "reset");
            layout["revision"] = Integer(0);
            layout["caps"] = new JObject { ["type"] = "array", ["items"] = item };
            Add(tools, "layout", "读取布局。set 传完整 caps，set 和 reset 均要求最新 revision。",
                layout, true, true);
            var clip = WriteFields();
            clip["action"] = Choice("get", "set", "validate", "trim", "linear", "record", "end");
            clip["clip"] = item;
            clip["startUs"] = Integer(0);
            clip["endUs"] = Integer(0);
            clip["id"] = Integer();
            clip["live"] = BooleanField();
            clip["rotation"] = Integer(0, 3);
            clip["area"] = new JObject { ["type"] = "array", ["items"] = number };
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
            play["clip"] = item;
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
                        driver.Active, driver.Keys, driver.Buttons, driver.Axes, driver.Fingers, phone.Recording,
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
                // 本机输入、录制和其他会话均不可抢占，仅空闲时授予控制权。
                if (_lease != null || driver.Active || phone.Recording)
                    throw new TQAFault("BUSY", "控制权已占用", 409);
                _owner = window;
                window.ExternalInput = true;
                _lease = Guid.NewGuid().ToString("N");
                _expires = EditorApplication.timeSinceStartup + 30;
                return Snapshot(new { lease = _lease, seconds = 30 });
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
                _expires = EditorApplication.timeSinceStartup + 30;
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
