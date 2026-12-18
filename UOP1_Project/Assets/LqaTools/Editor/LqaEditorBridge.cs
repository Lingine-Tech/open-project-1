#if UNITY_EDITOR
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LqaTools.Editor
{
    [InitializeOnLoad]
    public static class LqaEditorBridge
    {
        private const string Prefix = "http://127.0.0.1:18521/";
        private static HttpListener _listener;
        private static Thread _thread;
        private static volatile bool _running;
        private static bool _retryPending;
        private static int _retryCount;
        private static double _nextRetryAt;
        private static readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

        static LqaEditorBridge()
        {
            Start();
            LqaTools.Runtime.LqaHttpBridge.MoveGameViewCursor = MoveCursorInGameView;
            EditorApplication.update += OnUpdate;
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            AppDomain.CurrentDomain.DomainUnload += (_, __) => Stop();
            EditorApplication.quitting += Stop;
        }

#if UNITY_EDITOR_WIN
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);
#endif

        private static void MoveCursorInGameView(float normX, float normY)
        {
#if UNITY_EDITOR_WIN
            try
            {
                var gvType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
                var wins = gvType != null ? Resources.FindObjectsOfTypeAll(gvType) : null;
                if (wins == null || wins.Length == 0 || !(wins[0] is EditorWindow gv)) return;
                gv.Focus();
                Rect r = gv.position;
                float scale = EditorGUIUtility.pixelsPerPoint;
                SetCursorPos(
                    Mathf.RoundToInt((r.x + Mathf.Clamp01(normX) * r.width) * scale),
                    Mathf.RoundToInt((r.y + 22f + Mathf.Clamp01(normY) * Mathf.Max(1f, r.height - 22f)) * scale));
                mouse_event(0x0001, 1, 0, 0, UIntPtr.Zero);
                mouse_event(0x0001, -1, 0, 0, UIntPtr.Zero);
            }
            catch { }
#endif
        }

        private static void Start()
        {
            if (_running) return;
            HttpListener listener = null;
            try
            {
                listener = new HttpListener();
                listener.Prefixes.Add(Prefix);
                listener.Start();
                _listener = listener;
                _running = true;
                _retryPending = false;
                _retryCount = 0;
                _thread = new Thread(ListenLoop) { IsBackground = true };
                _thread.Start();
                Debug.Log("[LqaEditorBridge] Listening on " + Prefix);
            }
            catch (Exception ex)
            {
                try { listener?.Abort(); } catch { }
                try { listener?.Close(); } catch { }
                _listener = null;
                if (!_retryPending) Debug.LogWarning("[LqaEditorBridge] Failed to start, scheduling retry: " + ex.Message);
                _retryPending = true;
                _nextRetryAt = EditorApplication.timeSinceStartup + 0.25;
            }
        }

        private static void Stop()
        {
            _running = false;
            _retryPending = false;
            try { _listener?.Abort(); } catch { }
            try { _listener?.Close(); } catch { }
            _listener = null;
        }

        private static void OnUpdate()
        {
            if (_retryPending && !_running && EditorApplication.timeSinceStartup >= _nextRetryAt)
            {
                if (++_retryCount <= 24) Start();
                else _retryPending = false;
            }
            while (_mainThreadQueue.TryDequeue(out var act))
                try { act(); } catch (Exception ex) { Debug.LogException(ex); }
        }

        private static void ListenLoop()
        {
            while (_running && _listener != null && _listener.IsListening)
                try { var ctx = _listener.GetContext(); ThreadPool.QueueUserWorkItem(_ => HandleContext(ctx)); }
                catch { if (!_running) break; }
        }

        private static void HandleContext(HttpListenerContext ctx)
        {
            try
            {
                string path = (ctx.Request.Url.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
                if (string.IsNullOrEmpty(path)) path = "/";

                var done = new ManualResetEventSlim(false);
                string json = "{\"ok\":false,\"error\":\"unknown_endpoint\"}";
                int statusCode = 200;

                _mainThreadQueue.Enqueue(() =>
                {
                    try
                    {
                        if (path == "/status" || path == "/")
                        {
                            json = "{\"ok\":true,\"isPlaying\":" + B(EditorApplication.isPlaying)
                                + ",\"isPaused\":" + B(EditorApplication.isPaused)
                                + ",\"isCompiling\":" + B(EditorApplication.isCompiling)
                                + ",\"isUpdating\":" + B(EditorApplication.isUpdating)
                                + ",\"activeScene\":\"" + Esc(SceneManager.GetActiveScene().path)
                                + "\",\"persistentDataPath\":\"" + Esc(Application.persistentDataPath)
                                + "\",\"companyName\":\"" + Esc(Application.companyName)
                                + "\",\"productName\":\"" + Esc(Application.productName) + "\"}";
                        }
                        else if (path == "/play")
                        {
                            string scene = ctx.Request.QueryString["scene"];
                            if (!EditorApplication.isPlaying)
                            {
                                if (!string.IsNullOrEmpty(scene) && File.Exists(scene) && SceneManager.GetActiveScene().path != scene)
                                    EditorSceneManager.OpenScene(scene);
                                EditorApplication.isPlaying = true;
                            }
                            json = "{\"ok\":true,\"isPlaying\":" + B(EditorApplication.isPlaying)
                                + ",\"activeScene\":\"" + Esc(SceneManager.GetActiveScene().path) + "\"}";
                        }
                        else if (path == "/stop")
                        {
                            EditorApplication.isPlaying = false;
                            json = "{\"ok\":true,\"isPlaying\":false}";
                        }
                        else { statusCode = 404; json = "{\"ok\":false,\"error\":\"not_found\"}"; }
                    }
                    catch (Exception ex) { statusCode = 500; json = "{\"ok\":false,\"error\":\"" + Esc(ex.Message) + "\"}"; }
                    finally { done.Set(); }
                });

                if (!done.Wait(15000)) { statusCode = 504; json = "{\"ok\":false,\"error\":\"main_thread_timeout\"}"; }
                byte[] buf = Encoding.UTF8.GetBytes(json);
                ctx.Response.KeepAlive = false;
                ctx.Response.StatusCode = statusCode;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = buf.Length;
                ctx.Response.OutputStream.Write(buf, 0, buf.Length);
                ctx.Response.OutputStream.Close();
            }
            catch { }
        }

        private static string B(bool v) => v ? "true" : "false";
        private static string Esc(string s) =>
            string.IsNullOrEmpty(s) ? "" : s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
    }
}
#endif
