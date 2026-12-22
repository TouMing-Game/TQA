using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace TQA.Editor
{
    /// <summary>只在编辑器中运行。每次启动均拥有独立的监听器、任务队列和实例标识。</summary>
    [InitializeOnLoad]
    internal sealed class TQAServer
    {
        /// <summary>当前项目根目录。</summary>
        internal static readonly string Root = Path
            .GetDirectoryName(Application.dataPath)
            .Replace('\\', '/') + "/";
        /// <summary>本机项目名。</summary>
        internal static readonly string Project = new DirectoryInfo(Root).Name;
        /// <summary>区分同名项目的本机路径标识。</summary>
        internal static readonly string ProjectId = Hash128
            .Compute(Root)
            .ToString();
        /// <summary>本机设置前缀。</summary>
        private static readonly string Prefix = "TQA." + ProjectId + ".";
        /// <summary>当前服务实例。</summary>
        private static volatile TQAServer _active;
        /// <summary>该实例的任务调度状态，按需建立以隔离本机存储故障。</summary>
        private TaskService _tasks;
        /// <summary>在主线程取得当前监听实例的任务入口。</summary>
        internal static TaskService Tasks
        {
            get
            {
                TQAServer server = _active ??
                    throw new TQAFault("RELOADING", "请先启动 TQA 服务", 503);
                return server._tasks ??= new TaskService(Root);
            }
        }

        /// <summary>限制请求并发数。</summary>
        private readonly SemaphoreSlim _slots = new SemaphoreSlim(4);
        /// <summary>仅绑定本机 IPv4 回环。</summary>
        private readonly HttpListener _listener = new HttpListener();
        /// <summary>待主线程处理的请求。</summary>
        private readonly ConcurrentQueue<Action> _pending = new ConcurrentQueue<Action>();
        /// <summary>主线程执行前可撤销的服务生命周期。</summary>
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        /// <summary>当前授权令牌，为空时允许本机直连。</summary>
        internal readonly string Token;
        /// <summary>是否允许控制，服务重启时恢复只读。</summary>
        private static volatile bool _control;
        /// <summary>关闭授权时立即取消独占输入，避免按键一直按下。</summary>
        internal static bool Control
        {
            get => _control;
            set
            {
                _control = value && Running;
                if (!_control)
                {
                    _active?._tasks?.Interrupt("CONTROL_REVOKED");
                    ControlTools.Release();
                }
            }
        }
        /// <summary>当前启动标识。</summary>
        internal static string Instance { get; private set; }
        /// <summary>固定根链接。</summary>
        internal static string Url => $"http://127.0.0.1:{Port}/";
        /// <summary>本机指定的端口。</summary>
        internal static int Port { get; private set; }
        /// <summary>是否已启动。</summary>
        internal static bool Running => _active != null;
        /// <summary>最近一次工具执行状态，不包含请求参数。</summary>
        internal static volatile string Notice = "";
        /// <summary>是否在下次启动时恢复只读服务。</summary>
        internal static bool Auto
        {
            get => EditorPrefs.GetBool(Prefix + "Auto");
            set => EditorPrefs.SetBool(Prefix + "Auto", value);
        }
        /// <summary>本机令牌保护偏好。</summary>
        internal static bool Protected => EditorPrefs.GetBool(Prefix + "Protected", LegacyProtection);

        /// <summary>首次合并时沿用任一旧服务已要求的令牌保护，不继承自动启动授权。</summary>
        private static readonly bool LegacyProtection =
            EditorPrefs.GetBool("TDebug.AI." + ProjectId + ".Protected") ||
            EditorPrefs.GetBool("TControl." + Application.dataPath + ".Protect");

        /// <summary>恢复域重载前的监听意图，退出编辑器后仅保留显式设置的自动启动。</summary>
        static TQAServer()
        {
            int previousPort = EditorPrefs.GetInt("TDebug.AI." + ProjectId + ".Port", 17861);
            Port = EditorPrefs.GetInt(Prefix + "Port", previousPort);
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.quitting += Shutdown;
            if (SessionState.GetBool(Prefix + "Running", Auto))
                EditorApplication.delayCall += Restore;
        }

        /// <summary>在编辑器初始化完毕后恢复。</summary>
        private static void Restore()
        {
            if (!Running)
                Start(Port, Protected);
        }

        /// <summary>令牌仅在本次编辑器会话中保存，域重载后可继续使用。</summary>
        private TQAServer(bool protect)
        {
            if (protect)
            {
                Token = SessionState.GetString(Prefix + "Secret", "");
                if (string.IsNullOrEmpty(Token))
                {
                    Token = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
                    SessionState.SetString(Prefix + "Secret", Token);
                }
            }
        }

        /// <summary>按指定端口启动，禁止自动跳到其他实例。</summary>
        internal static void Start(int port, bool protect)
        {
            if (Running)
                return;
            // 只允许非特权端口，错误时保留原有端口偏好。
            if (port < 1024 || port > 65535)
            {
                Notice = "端口应在 1024 到 65535 之间";
                return;
            }
            // 在主线程加载任务 Schema 和示例，避免首个网络请求从后台调用 AssetDatabase。
            _ = TQATools.Definitions;
            var server = new TQAServer(protect);
            try
            {
                server._listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                server._listener.Start();
            }
            catch (Exception error)
            {
                server._listener.Close();
                Notice = $"无法监听 {port}，请检查端口占用。{error.Message}";
                return;
            }

            Port = port;
            EditorPrefs.SetInt(Prefix + "Port", port);
            EditorPrefs.SetBool(Prefix + "Protected", protect);
            Instance = $"{Guid.NewGuid():N}";
            Control = false;
            Notice = "就绪";
            _active = server;
            try
            {
                _ = Tasks;
            }
            catch (Exception error)
            {
                Notice = "任务存储不可用 " + error.GetType().Name;
            }
            SessionState.SetBool(Prefix + "Running", true);
            EditorApplication.update += Pump;
            _ = Task.Run(server.Listen);
        }

        /// <summary>仅由本机用户复制凭据。</summary>
        internal static void CopyToken()
        {
            if (Running && Protected)
                EditorGUIUtility.systemCopyBuffer = _active.Token;
        }

        /// <summary>手动停止同时撤销令牌。</summary>
        internal static void Stop()
        {
            SessionState.SetBool(Prefix + "Running", false);
            SessionState.EraseString(Prefix + "Secret");
            Shutdown();
        }

        /// <summary>及时释放端口并取消尚未执行的操作。</summary>
        private static void Shutdown()
        {
            EditorApplication.delayCall -= Restore;
            EditorApplication.update -= Pump;
            TQAServer server = _active;
            server?._tasks?.Interrupt("INTERRUPTED");
            _active = null;
            Notice = "";
            if (server != null)
            {
                server._lifetime.Cancel();
                server._listener.Close();
            }
            Control = false;
        }

        /// <summary>每次编辑器更新最多执行一个快照或控制任务。</summary>
        private static void Pump()
        {
            ControlTools.CheckLease();
            if (_active != null && _active._pending.TryDequeue(out Action action))
                action();
            _active?._tasks?.Tick();
        }

        /// <summary>在后台接受连接，限制并发请求，避免占用编辑器线程。</summary>
        private async Task Listen()
        {
            while (_active == this)
            {
                try
                {
                    HttpListenerContext context = await _listener.GetContextAsync();
                    if (!_slots.Wait(0))
                    {
                        context.Response.StatusCode = 503;
                        context.Response.Close();
                        continue;
                    }
                    _ = Task.Run(() => Serve(context));
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (HttpListenerException)
                {
                    if (_active != this)
                        return;
                    await Task.Delay(100);
                }
            }
        }

        /// <summary>处理单个连接并确保断开后归还并发配额。</summary>
        private async Task Serve(HttpListenerContext context)
        {
            try
            {
                await TQAHttp.Handle(this, context);
            }
            catch (Exception error)
            {
                if (_active == this)
                    Notice = "连接中断 " + error.GetType().Name;
            }
            finally
            {
                _slots.Release();
                context.Response.Close();
            }
        }

        /// <summary>请求超时和执行互斥，一旦主线程接管即等待确定结果。</summary>
        internal async Task<JObject> Call(string name, JObject args)
        {
            TQATools.Validate(name, args);
            if (_active != this)
                throw new TQAFault("RELOADING", "服务已重启", 503);
            var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(5000);
            int claimed = 0;
            using var registration = deadline.Token.Register(() =>
            {
                if (Interlocked.Exchange(ref claimed, 1) == 0)
                    completion.TrySetException(new TQAFault("BUSY", "主线程忙，请稍后重试", 503));
            });
            // 主线程阻塞期间限制已超时但尚未出队的残留任务。
            if (_pending.Count >= 12)
                throw new TQAFault("BUSY", "请求积压，请稍后重试", 503);
            _pending.Enqueue(() =>
            {
                if (Interlocked.Exchange(ref claimed, 1) != 0)
                    return;
                try
                {
                    completion.SetResult(TQATools.Execute(name, args));
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
            });

            var timer = System.Diagnostics.Stopwatch.StartNew();
            string state = "成功";
            try
            {
                object value = await completion.Task;
                if (value is TQAHistory history)
                    return history.Read(name, args);
                return (JObject)value;
            }
            catch (Exception)
            {
                state = "失败";
                throw;
            }
            finally
            {
                if (_active == this)
                    Notice = $"{DateTime.Now:HH:mm:ss}  {name}  {state}  {timer.ElapsedMilliseconds} ms";
            }
        }
    }
}
