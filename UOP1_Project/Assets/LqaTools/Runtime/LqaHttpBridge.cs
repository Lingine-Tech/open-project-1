using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace LqaTools.Runtime
{
    public partial class LqaHttpBridge : MonoBehaviour
    {
        partial void AppendUiToolkitTree(bool visibleOnly, StringBuilder sb, ref bool first);
        partial void TryExecuteUiToolkitAction(string action, string target, string value, string json, ref string response);

        private const string Prefix = "http://127.0.0.1:18520/";
        private const int MaxLogs = 200;
        private const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private const BindingFlags PubStat = BindingFlags.Public | BindingFlags.Static;
        private static readonly string[] UguiEventProps = { "onClick", "onValueChanged", "onEndEdit" };
        private static readonly Vector3[] _corners = new Vector3[4];
        private static readonly List<RaycastResult> _raycastBuf = new List<RaycastResult>(16);

        private static LqaHttpBridge _instance;
        public static Action<float, float> MoveGameViewCursor;
        private HttpListener _listener;
        private Thread _listenThread;
        private volatile bool _running;
        private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();
        private readonly Queue<string> _logs = new Queue<string>();
        private readonly object _logLock = new object();

        private static bool _reflInit, _inputSysInit;
        private static Type _tmpTextType, _tmpInputType, _tmpDropdownType, _locEventType, _locSettingsType;
        private static PropertyInfo _tmpTextProp, _locStringRefProp, _locSelectedLocaleProp, _locAvailableLocalesProp;
        private static Type _kbType, _ksType, _keyEnum;
        private static PropertyInfo _kbCurrentProp;
        private static MethodInfo _queueStateGen, _inputSysUpdate;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoInit()
        {
            if (_instance != null) return;
            var go = new GameObject("[LqaHttpBridge]");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<LqaHttpBridge>();
        }

        private void Awake()
        {
            if (_instance != null && _instance != this) { Destroy(gameObject); return; }
            _instance = this;
            DontDestroyOnLoad(gameObject);
            InitReflection();
            Application.logMessageReceived += OnLogMessage;
            StartServer();
        }

        private void OnDestroy() { Application.logMessageReceived -= OnLogMessage; StopServer(); if (_instance == this) _instance = null; }
        private void OnApplicationQuit() => StopServer();

        private void Update()
        {
            while (_mainQueue.TryDequeue(out var act))
                try { act(); } catch (Exception ex) { Debug.LogException(ex); }
        }

        private void OnLogMessage(string condition, string stackTrace, LogType type)
        {
            string entry = "{\"type\":\"" + Esc(type.ToString()) + "\",\"frame\":" + Time.frameCount + ",\"message\":\"" + Esc(condition) + "\"}";
            lock (_logLock) { _logs.Enqueue(entry); while (_logs.Count > MaxLogs) _logs.Dequeue(); }
        }

        private void StartServer()
        {
            if (_running) return;
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add(Prefix);
                _listener.Start();
                _running = true;
                (_listenThread = new Thread(ListenLoop) { IsBackground = true }).Start();
                Debug.Log("[LqaHttpBridge] Listening on " + Prefix);
            }
            catch (Exception ex) { Debug.LogWarning("[LqaHttpBridge] Failed to start listener: " + ex.Message); }
        }

        private void StopServer()
        {
            _running = false;
            try { _listener?.Abort(); } catch { }
            try { _listener?.Close(); } catch { }
            _listener = null;
        }

        private void ListenLoop()
        {
            while (_running && _listener != null && _listener.IsListening)
                try { var ctx = _listener.GetContext(); ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx)); }
                catch { if (!_running) break; }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            try
            {
                string path = (ctx.Request.Url.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant(), body = "";
                if (ctx.Request.HasEntityBody)
                    using (var sr = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8)) body = sr.ReadToEnd();

                var done = new ManualResetEventSlim(false);
                string jsonResp = Err("unhandled");
                int statusCode = 200;
                _mainQueue.Enqueue(() =>
                {
                    bool asyncResp = false;
                    try
                    {
                        if (path == "/ui_tree") jsonResp = BuildUiTreeJson(ctx.Request.QueryString["visible_only"] != "false");
                        else if (path == "/logs") jsonResp = BuildLogsJson(ctx.Request.QueryString["clear"] == "true");
                        else if (path == "/screenshot")
                        {
                            string outPath = ctx.Request.QueryString["path"] ?? Path.Combine(Path.GetTempPath(), "lqa_shot_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") + ".png");
                            asyncResp = true;
                            StartCoroutine(CaptureScreenshotCoroutine(outPath, r => { jsonResp = r; done.Set(); }));
                        }
                        else if (path == "/action") jsonResp = ExecuteAction(body);
                        else { statusCode = 404; jsonResp = Err("unknown_endpoint"); }
                    }
                    catch (Exception ex) { statusCode = 500; jsonResp = Err(ex.Message); }
                    finally { if (!asyncResp) done.Set(); }
                });

                if (!done.Wait(8000)) { statusCode = 504; jsonResp = Err("main_thread_timeout"); }
                byte[] bytes = Encoding.UTF8.GetBytes(jsonResp);
                ctx.Response.KeepAlive = false;
                ctx.Response.StatusCode = statusCode;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
            }
            catch { }
        }

        private string BuildLogsJson(bool clear)
        {
            string[] copy;
            lock (_logLock) { copy = _logs.ToArray(); if (clear) _logs.Clear(); }
            return "{\"ok\":true,\"logs\":[" + string.Join(",", copy) + "]}";
        }

        private IEnumerator CaptureScreenshotCoroutine(string outPath, Action<string> done)
        {
            yield return new WaitForEndOfFrame();
            try
            {
                string dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tex = ScreenCapture.CaptureScreenshotAsTexture();
                byte[] png = tex.EncodeToPNG();
                int w = tex.width, h = tex.height;
                Destroy(tex);
                File.WriteAllBytes(outPath, png);
                done("{\"ok\":true,\"path\":\"" + Esc(outPath) + "\",\"w\":" + w + ",\"h\":" + h + "}");
            }
            catch (Exception ex) { done(Err(ex.Message)); }
        }

        private string BuildUiTreeJson(bool visibleOnly)
        {
            var sb = new StringBuilder(8192);
            sb.Append("{\"ok\":true,\"scene\":\"").Append(Esc(SceneManager.GetActiveScene().name))
              .Append("\",\"locale\":\"").Append(Esc(GetCurrentLocaleCode()))
              .Append("\",\"screen\":{\"w\":").Append(Screen.width).Append(",\"h\":").Append(Screen.height)
              .Append("},\"elements\":[");
            bool first = true;
            foreach (var canvas in FindObjectsOfType<Canvas>())
                if (canvas.isRootCanvas && canvas.gameObject.activeInHierarchy)
                    TraverseCanvas(canvas.transform, canvas, canvas.name, visibleOnly, sb, ref first);
            AppendUiToolkitTree(visibleOnly, sb, ref first);
            return sb.Append("]}").ToString();
        }

        private static void AppendElementJson(
            StringBuilder sb, ref bool first, int id, string path, string name, string role,
            string handler, bool visible, bool interactable, string occludedBy, string text,
            string locTable, string locKey, Rect sr, string metaJson, string[] capabilities = null)
        {
            if (!first) sb.Append(",");
            first = false;
            sb.Append("{\"id\":").Append(id).Append(",\"path\":\"").Append(Esc(path))
              .Append("\",\"name\":\"").Append(Esc(name)).Append("\",\"role\":\"").Append(Esc(role)).Append("\"");
            if (capabilities != null)
            {
                sb.Append(",\"capabilities\":[");
                for (int c = 0; c < capabilities.Length; c++) sb.Append(c > 0 ? ",\"" : "\"").Append(capabilities[c]).Append("\"");
                sb.Append("]");
            }
            if (!string.IsNullOrEmpty(handler)) sb.Append(",\"handler\":\"").Append(Esc(handler)).Append("\"");
            sb.Append(",\"visible\":").Append(BoolJson(visible)).Append(",\"interactable\":").Append(BoolJson(interactable))
              .Append(",\"occludedBy\":\"").Append(Esc(occludedBy)).Append("\",\"text\":\"").Append(Esc(text))
              .Append("\",\"locTable\":\"").Append(Esc(locTable)).Append("\",\"locKey\":\"").Append(Esc(locKey))
              .Append("\",\"rect\":[").Append(Fmt(sr.x, "F1")).Append(",").Append(Fmt(sr.y, "F1"))
              .Append(",").Append(Fmt(sr.width, "F1")).Append(",").Append(Fmt(sr.height, "F1")).Append("]");
            if (!string.IsNullOrEmpty(metaJson)) sb.Append(",\"meta\":").Append(metaJson);
            sb.Append("}");
        }

        private static string[] IndexedChildSegments(int count, Func<int, string> getSeg)
        {
            var segs = new string[count];
            if (count == 1) { segs[0] = getSeg(0); return segs; }
            var totals = new Dictionary<string, int>(count);
            for (int i = 0; i < count; i++) { string s = getSeg(i); segs[i] = s; totals[s] = totals.TryGetValue(s, out int n) ? n + 1 : 1; }
            var seen = new Dictionary<string, int>(totals.Count);
            for (int i = 0; i < count; i++)
            {
                string s = segs[i];
                int idx = seen.TryGetValue(s, out int v) ? v : 0;
                seen[s] = idx + 1;
                if (totals[s] > 1) segs[i] = s + "[" + idx + "]";
            }
            return segs;
        }

        private void TraverseCanvas(Transform t, Canvas rootCanvas, string curPath, bool visibleOnly, StringBuilder sb, ref bool first)
        {
            if (t == null || (visibleOnly && !t.gameObject.activeInHierarchy)) return;
            var go = t.gameObject;
            var rt = go.GetComponent<RectTransform>();
            if (rt != null)
            {
                string role = DetectRole(go), textVal = ExtractTextInfo(go);
                ExtractLocalizationKey(go, out string locTable, out string locKey);
                bool hasInter = role != "text";
                if (hasInter || !string.IsNullOrEmpty(textVal) || !string.IsNullOrEmpty(locKey))
                {
                    Rect sr = GetScreenRect(rt, rootCanvas);
                    bool onScreen = sr.width > 0.5f && sr.height > 0.5f && GetEffectiveAlpha(go) > 0.01f
                        && sr.xMax > 0 && sr.xMin < Screen.width && sr.yMax > 0 && sr.yMin < Screen.height;
                    if (!visibleOnly || onScreen)
                    {
                        bool interactable = IsControlInteractable(go, role, go.GetComponent<Selectable>());
                        string occludedBy = hasInter && onScreen ? DetectOcclusion(go, sr) : "";
                        if (hasInter && string.IsNullOrEmpty(textVal)) textVal = FindChildLabel(go);
                        AppendElementJson(sb, ref first, go.GetInstanceID(), curPath, t.name, role,
                            hasInter ? ExtractUguiHandler(go) : "", onScreen, interactable, occludedBy, textVal,
                            locTable, locKey, sr, BuildControlMetaJson(go, role), hasInter ? DetectUguiCapabilities(go, role) : null);
                    }
                }
            }
            if (t.childCount == 0) return;
            var segs = IndexedChildSegments(t.childCount, i => t.GetChild(i).name);
            for (int i = 0; i < segs.Length; i++)
                TraverseCanvas(t.GetChild(i), rootCanvas, curPath + "/" + segs[i], visibleOnly, sb, ref first);
        }

        private string DetectOcclusion(GameObject target, Rect r)
        {
            var es = EventSystem.current;
            if (es == null) return "";
            _raycastBuf.Clear();
            es.RaycastAll(new PointerEventData(es) { position = new Vector2(r.x + r.width * 0.5f, Screen.height - (r.y + r.height * 0.5f)) }, _raycastBuf);
            var top = _raycastBuf.Count > 0 ? _raycastBuf[0].gameObject : null;
            return (top == null || top == target || top.transform.IsChildOf(target.transform) || target.transform.IsChildOf(top.transform)) ? "" : GetPath(top.transform);
        }

        private string FindChildLabel(GameObject root)
        {
            var texts = new List<string>();
            CollectChildTexts(root.transform, root.transform, texts);
            return string.Join(" ", texts).Trim();
        }

        private void CollectChildTexts(Transform cur, Transform root, List<string> acc)
        {
            for (int i = 0; i < cur.childCount; i++)
            {
                var child = cur.GetChild(i);
                if (!child.gameObject.activeInHierarchy || (child != root && child.GetComponent<Selectable>() != null)) continue;
                string t = ExtractTextInfo(child.gameObject);
                if (!string.IsNullOrEmpty(t)) acc.Add(t.Trim());
                CollectChildTexts(child, root, acc);
            }
        }

        private static bool IsControlInteractable(GameObject go, string role, Selectable sel)
        {
            if (sel != null) return sel.IsInteractable();
            if (role == "scroll") { var sr = go.GetComponent<ScrollRect>(); return sr != null && sr.enabled; }
            if (role == "clickable" || role == "draggable" || role == "hoverable" || role == "dropzone")
                return !(go.GetComponent<Graphic>() is Graphic g) || g.raycastTarget;
            return false;
        }

        private static string[] DetectUguiCapabilities(GameObject go, string role)
        {
            var caps = new List<string>(4);
            if (role == "button" || role == "clickable" || role == "selectable") caps.Add("click");
            else if (role != "draggable" && role != "hoverable" && role != "dropzone") caps.Add(role);
            if (go.GetComponent<IPointerEnterHandler>() != null && !caps.Contains("hover")) caps.Add("hover");
            if ((go.GetComponent<IBeginDragHandler>() != null || go.GetComponent<IDragHandler>() != null) && !caps.Contains("drag")) caps.Add("drag");
            if (go.GetComponent<IDropHandler>() != null && !caps.Contains("drop")) caps.Add("drop");
            return caps.Count > 0 ? caps.ToArray() : null;
        }

        private static string DetectRole(GameObject go)
        {
            if (go.GetComponent<Button>() != null) return "button";
            if (go.GetComponent<Toggle>() != null) return "toggle";
            if (go.GetComponent<Slider>() != null) return "slider";
            if (go.GetComponent<InputField>() != null || (_tmpInputType != null && go.GetComponent(_tmpInputType) != null)) return "input";
            if (go.GetComponent<Dropdown>() != null || (_tmpDropdownType != null && go.GetComponent(_tmpDropdownType) != null)) return "dropdown";
            if (go.GetComponent<ScrollRect>() != null) return "scroll";
            if (go.GetComponent<Scrollbar>() != null) return "scrollbar";
            if (go.GetComponent<Selectable>() != null) return "selectable";
            if (go.GetComponent<IPointerClickHandler>() != null) return "clickable";
            if (go.GetComponent<IBeginDragHandler>() != null || go.GetComponent<IDragHandler>() != null) return "draggable";
            if (go.GetComponent<IPointerEnterHandler>() != null) return "hoverable";
            if (go.GetComponent<IDropHandler>() != null) return "dropzone";
            return "text";
        }

        private static string FormatDropdownMeta(int val, IList optList, Func<object, string> getText)
        {
            int count = optList != null ? optList.Count : 0;
            var opts = new List<string>(Mathf.Min(count, 50));
            for (int i = 0; i < count && i < 50; i++) opts.Add("\"" + Esc(getText(optList[i]) ?? "") + "\"");
            return "{\"value\":" + val + ",\"optionCount\":" + count + ",\"options\":[" + string.Join(",", opts) + "]}";
        }

        private static string FormatInputMeta(string txt, bool readOnly, int charLimit) =>
            "{\"inputText\":\"" + Esc(txt ?? "") + "\",\"readOnly\":" + BoolJson(readOnly) + ",\"characterLimit\":" + charLimit + "}";

        private static string FormatRangeMeta(float val, float norm, float min, float max, bool whole)
        {
            string fmt = whole ? "F0" : "F4";
            return "{\"value\":" + Fmt(val, fmt) + ",\"normalized\":" + Fmt(norm)
                + ",\"min\":" + Fmt(min, fmt) + ",\"max\":" + Fmt(max, fmt) + ",\"wholeNumbers\":" + BoolJson(whole) + "}";
        }

        private static string FormatScrollMeta(bool horz, bool vert, bool canX, bool canY, float sx, float sy) =>
            "{\"horizontal\":" + BoolJson(horz) + ",\"vertical\":" + BoolJson(vert)
            + ",\"canScrollX\":" + BoolJson(canX) + ",\"canScrollY\":" + BoolJson(canY)
            + ",\"scrollX\":" + Fmt(sx) + ",\"scrollY\":" + Fmt(sy) + "}";

        private static object GetProp(object obj, string name) => obj?.GetType().GetProperty(name)?.GetValue(obj);

        private static string BuildControlMetaJson(GameObject go, string role)
        {
            try
            {
                if (role == "toggle" && go.GetComponent<Toggle>() is Toggle tg) return "{\"isOn\":" + BoolJson(tg.isOn) + "}";
                if (role == "slider" && go.GetComponent<Slider>() is Slider sl) return FormatRangeMeta(sl.value, sl.normalizedValue, sl.minValue, sl.maxValue, sl.wholeNumbers);
                if (role == "scrollbar" && go.GetComponent<Scrollbar>() is Scrollbar sb) return "{\"value\":" + Fmt(sb.value) + ",\"size\":" + Fmt(sb.size) + ",\"steps\":" + sb.numberOfSteps + "}";
                if (role == "scroll" && go.GetComponent<ScrollRect>() is ScrollRect sr)
                {
                    var vp = sr.viewport != null ? sr.viewport : sr.GetComponent<RectTransform>();
                    bool canX = sr.content != null && vp != null && sr.horizontal && sr.content.rect.width > vp.rect.width + 1f;
                    bool canY = sr.content != null && vp != null && sr.vertical && sr.content.rect.height > vp.rect.height + 1f;
                    return FormatScrollMeta(sr.horizontal, sr.vertical, canX, canY, sr.horizontalNormalizedPosition, sr.verticalNormalizedPosition);
                }
                if (role == "dropdown" && ((Component)go.GetComponent<Dropdown>() ?? (_tmpDropdownType != null ? go.GetComponent(_tmpDropdownType) : null)) is Component dd)
                    return FormatDropdownMeta(Convert.ToInt32(GetProp(dd, "value") ?? 0), GetProp(dd, "options") as IList, o => GetProp(o, "text") as string);
                if (role == "input" && ((Component)go.GetComponent<InputField>() ?? (_tmpInputType != null ? go.GetComponent(_tmpInputType) : null)) is Component inp)
                    return FormatInputMeta(GetProp(inp, "text") as string, Convert.ToBoolean(GetProp(inp, "readOnly") ?? false), Convert.ToInt32(GetProp(inp, "characterLimit") ?? 0));
            }
            catch { }
            return "";
        }

        private static float GetEffectiveAlpha(GameObject go)
        {
            float alpha = 1f;
            for (Transform cur = go.transform; cur != null; cur = cur.parent)
                if (cur.GetComponent<CanvasGroup>() is CanvasGroup cg) { alpha *= cg.alpha; if (cg.ignoreParentGroups) break; }
            return alpha;
        }

        private static Rect GetScreenRect(RectTransform rt, Canvas rootCanvas)
        {
            rt.GetWorldCorners(_corners);
            Camera cam = (rootCanvas != null && rootCanvas.renderMode != RenderMode.ScreenSpaceOverlay)
                ? (rootCanvas.worldCamera != null ? rootCanvas.worldCamera : Camera.main) : null;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                Vector2 sp = RectTransformUtility.WorldToScreenPoint(cam, _corners[i]);
                float topY = Screen.height - sp.y;
                if (sp.x < minX) minX = sp.x; if (sp.x > maxX) maxX = sp.x;
                if (topY < minY) minY = topY; if (topY > maxY) maxY = topY;
            }
            return new Rect(minX, minY, Mathf.Max(0, maxX - minX), Mathf.Max(0, maxY - minY));
        }

        private static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                if (asm.GetType(fullName) is Type t) return t;
            return null;
        }

        private static void InitReflection()
        {
            if (_reflInit) return;
            _reflInit = true;
            _tmpTextType = FindType("TMPro.TMP_Text");
            _tmpInputType = FindType("TMPro.TMP_InputField");
            _tmpDropdownType = FindType("TMPro.TMP_Dropdown");
            _locEventType = FindType("UnityEngine.Localization.Components.LocalizeStringEvent");
            _locSettingsType = FindType("UnityEngine.Localization.Settings.LocalizationSettings");
            _tmpTextProp = _tmpTextType?.GetProperty("text");
            _locStringRefProp = _locEventType?.GetProperty("StringReference");
            _locSelectedLocaleProp = _locSettingsType?.GetProperty("SelectedLocale", PubStat);
            _locAvailableLocalesProp = _locSettingsType?.GetProperty("AvailableLocales", PubStat);
        }

        private static string ExtractTextInfo(GameObject go)
        {
            if (go.GetComponent<Text>() is Text uiText && uiText.enabled) return uiText.text ?? "";
            if (_tmpTextType != null && go.GetComponent(_tmpTextType) is Behaviour comp && comp.enabled)
                return (_tmpTextProp?.GetValue(comp) as string) ?? "";
            return "";
        }

        private static string ExtractUnityEventHandler(UnityEventBase evt)
        {
            if (evt == null) return "";
            var names = new List<string>();
            try
            {
                for (int i = 0; i < evt.GetPersistentEventCount(); i++)
                {
                    var target = evt.GetPersistentTarget(i);
                    string method = evt.GetPersistentMethodName(i);
                    if (target != null && !string.IsNullOrEmpty(method))
                    {
                        string sig = target.GetType().FullName + "." + method;
                        if (!names.Contains(sig)) names.Add(sig);
                    }
                }
                var calls = typeof(UnityEventBase).GetField("m_Calls", AnyInst)?.GetValue(evt);
                if (calls?.GetType().GetField("m_RuntimeCalls", AnyInst)?.GetValue(calls) is IEnumerable runtimeList)
                    foreach (var inv in runtimeList)
                        if (inv != null)
                            foreach (var f in inv.GetType().GetFields(AnyInst))
                                if (typeof(Delegate).IsAssignableFrom(f.FieldType) && f.GetValue(inv) is Delegate del && del.Method != null)
                                {
                                    string decl = del.Method.DeclaringType?.FullName ?? "";
                                    string sig = string.IsNullOrEmpty(decl) ? del.Method.Name : (decl + "." + del.Method.Name);
                                    if (!names.Contains(sig)) names.Add(sig);
                                }
            }
            catch { }
            return names.Count > 0 ? string.Join("|", names) : "";
        }

        private static string ExtractUguiHandler(GameObject go)
        {
            if (go == null) return "";
            var comps = go.GetComponents<Component>();
            foreach (var c in comps)
            {
                if (c == null) continue;
                foreach (var p in UguiEventProps)
                    if (ExtractUnityEventHandler(GetProp(c, p) as UnityEventBase) is string h && !string.IsNullOrEmpty(h)) return h;
                if (c is EventTrigger et && et.triggers != null)
                    foreach (var entry in et.triggers)
                        if (ExtractUnityEventHandler(entry?.callback) is string h && !string.IsNullOrEmpty(h)) return h;
            }
            foreach (var c in comps)
            {
                if (!(c is MonoBehaviour mb)) continue;
                var tp = mb.GetType();
                if ((tp.Namespace ?? "").StartsWith("UnityEngine", StringComparison.Ordinal)) continue;
                if (mb is IPointerClickHandler) return tp.FullName + ".OnPointerClick";
                if (mb is IBeginDragHandler || mb is IDragHandler) return tp.FullName + ".OnDrag";
                if (mb is IPointerEnterHandler) return tp.FullName + ".OnPointerEnter";
                if (mb is ISubmitHandler) return tp.FullName + ".OnSubmit";
                if (mb is IPointerDownHandler) return tp.FullName + ".OnPointerDown";
            }
            return "";
        }

        private static void ExtractLocalizationKey(GameObject go, out string tableName, out string entryKey)
        {
            tableName = entryKey = "";
            if (_locEventType == null || _locStringRefProp == null) return;
            var comp = go.GetComponent(_locEventType);
            if (comp == null) return;
            try
            {
                var strRef = _locStringRefProp.GetValue(comp);
                object tv = GetProp(strRef, "TableReference"), ev = GetProp(strRef, "TableEntryReference");
                if (tv != null) tableName = (GetProp(tv, "TableCollectionName") as string) ?? tv.ToString();
                if (ev != null)
                {
                    entryKey = (GetProp(ev, "Key") as string) ?? "";
                    if (string.IsNullOrEmpty(entryKey) && _locSettingsType != null && tv != null)
                    {
                        long keyId = Convert.ToInt64(GetProp(ev, "KeyId") ?? 0L);
                        if (keyId != 0) entryKey = ResolveKeyFromKeyId(tv, keyId) is string k && !string.IsNullOrEmpty(k) ? k : "#" + keyId;
                    }
                }
            }
            catch { }
        }

        private static string ResolveKeyFromKeyId(object tableRef, long keyId)
        {
            try
            {
                var strDb = _locSettingsType.GetProperty("StringDatabase", PubStat)?.GetValue(null);
                if (strDb == null) return "";
                foreach (var m in strDb.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != "GetTable") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 2 && ps[0].ParameterType.IsInstanceOfType(tableRef))
                    {
                        var table = m.Invoke(strDb, new object[] { tableRef, null });
                        var shared = GetProp(table, "SharedData");
                        var entry = shared?.GetType().GetMethod("GetEntry", new[] { typeof(long) })?.Invoke(shared, new object[] { keyId });
                        if (GetProp(entry, "Key") is string key && !string.IsNullOrEmpty(key)) return key;
                    }
                }
            }
            catch { }
            return "";
        }

        private static string GetLocaleCode(object loc) =>
            loc == null ? "" : (GetProp(GetProp(loc, "Identifier"), "Code") as string) ?? loc.ToString();

        private static string GetCurrentLocaleCode()
        {
            try { return _locSelectedLocaleProp != null ? GetLocaleCode(_locSelectedLocaleProp.GetValue(null)) : ""; }
            catch { return ""; }
        }

        private static string SetLocaleByCode(string targetCode)
        {
            if (_locAvailableLocalesProp == null || _locSelectedLocaleProp == null) return "Unity Localization not available";
            if (string.Equals(GetCurrentLocaleCode(), targetCode, StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                if (!(GetProp(_locAvailableLocalesProp.GetValue(null), "Locales") is IEnumerable locales)) return "No available locales";
                foreach (var loc in locales)
                    if (string.Equals(GetLocaleCode(loc), targetCode, StringComparison.OrdinalIgnoreCase)) { _locSelectedLocaleProp.SetValue(null, loc); return null; }
                return "Locale not found: " + targetCode;
            }
            catch (Exception ex) { return ex.Message; }
        }

        private static string BoolJson(bool v) => v ? "true" : "false";
        private static string Fmt(float v, string f = "F4") => v.ToString(f, CultureInfo.InvariantCulture);
        private static string Err(string msg) => "{\"ok\":false,\"error\":\"" + Esc(msg) + "\"}";
        private static string OkJson(string action, string target = null, string extra = null) =>
            "{\"ok\":true,\"action\":\"" + Esc(action) + "\""
            + (target != null ? ",\"target\":\"" + Esc(target) + "\"" : "")
            + (!string.IsNullOrEmpty(extra) ? "," + extra : "") + "}";

        private static bool ParseToggle(string value, bool current) =>
            string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ? true
            : (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ? false : !current);

        private static Vector2 ResolveDragDest(Vector2 srcPos, string value, Vector2? destCenter)
        {
            if (destCenter.HasValue) return destCenter.Value;
            if (!string.IsNullOrEmpty(value) && value.Contains(","))
            {
                var p = value.Split(',');
                if (p.Length >= 2 && float.TryParse(p[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float dx)
                    && float.TryParse(p[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float dy))
                    return srcPos + new Vector2(dx, dy);
            }
            return srcPos + new Vector2(80f, 0f);
        }

        private static void ParseSegmentIndex(string raw, out string name, out int idx)
        {
            idx = 0;
            int lb = raw.LastIndexOf('[');
            if (lb > 0 && raw.EndsWith("]")) { int.TryParse(raw.Substring(lb + 1, raw.Length - lb - 2), out idx); name = raw.Substring(0, lb); }
            else name = raw;
        }

        private static GameObject Exec<T>(GameObject go, BaseEventData e, ExecuteEvents.EventFunction<T> fn) where T : IEventSystemHandler =>
            ExecuteEvents.ExecuteHierarchy(go, e, fn);

        private static bool TryResolveActiveTarget(string target, out GameObject go, out string err)
        {
            go = FindTarget(target);
            err = go == null ? Err("Target not found: " + target) : (!go.activeInHierarchy ? Err("Target inactive: " + target) : null);
            return err == null;
        }

        private static bool TryResolveSelectable<T>(string target, string label, out GameObject go, out T comp, out string err) where T : Selectable
        {
            comp = null;
            if (!TryResolveActiveTarget(target, out go, out err)) return false;
            comp = go.GetComponent<T>();
            if (comp == null || !comp.IsInteractable()) { err = Err(label + " unavailable: " + target); return false; }
            return true;
        }

        private string ExecuteAction(string json)
        {
            string action = ExtractJsonString(json, "action").ToLowerInvariant();
            string target = ExtractJsonString(json, "target"), value = ExtractJsonString(json, "value");
            var ci = CultureInfo.InvariantCulture;

            if (action == "set_locale")
                return SetLocaleByCode(value) is string e ? Err(e) : OkJson("set_locale", null, "\"locale\":\"" + Esc(GetCurrentLocaleCode()) + "\"");

            string uitkResp = null;
            TryExecuteUiToolkitAction(action, target, value, json, ref uitkResp);
            if (uitkResp != null) return uitkResp;

            if (action == "click")
            {
                if (!TryResolveActiveTarget(target, out var go, out var err)) return err;
                var sel = go.GetComponent<Selectable>();
                if (sel != null && !sel.IsInteractable()) return Err("Target not interactable: " + target);
                var es = EventSystem.current;
                if (es == null) return Err("No EventSystem.current");
                var ptr = new PointerEventData(es) { position = GetCenterScreenPos(go) };
                Exec(go, ptr, ExecuteEvents.pointerEnterHandler);
                Exec(go, ptr, ExecuteEvents.pointerDownHandler);
                Exec(go, ptr, ExecuteEvents.pointerUpHandler);
                var clicked = Exec(go, ptr, ExecuteEvents.pointerClickHandler);
                Exec(go, ptr, ExecuteEvents.pointerExitHandler);
                if (clicked == null) { if (sel is Button btn) btn.onClick.Invoke(); else if (sel is Toggle tg) tg.isOn = !tg.isOn; }
                return OkJson("click", GetPath(go.transform));
            }
            if (action == "toggle")
            {
                if (!TryResolveSelectable(target, "Toggle", out var go, out Toggle tg, out var err)) return err;
                tg.isOn = ParseToggle(value, tg.isOn);
                return OkJson("toggle", GetPath(go.transform), "\"isOn\":" + BoolJson(tg.isOn));
            }
            if (action == "set_slider" || action == "slider")
            {
                if (!TryResolveSelectable(target, "Slider", out var go, out Slider sl, out var err)) return err;
                if (!float.TryParse(value, NumberStyles.Float, ci, out float num)) return Err("Invalid slider value: " + value);
                if (ExtractJsonString(json, "mode").ToLowerInvariant() == "raw") sl.value = Mathf.Clamp(num, sl.minValue, sl.maxValue);
                else sl.normalizedValue = Mathf.Clamp01(num);
                return OkJson("set_slider", GetPath(go.transform), "\"value\":" + Fmt(sl.value) + ",\"normalized\":" + Fmt(sl.normalizedValue));
            }
            if (action == "set_scrollbar" || action == "scrollbar")
            {
                if (!TryResolveSelectable(target, "Scrollbar", out var go, out Scrollbar sb, out var err)) return err;
                if (!float.TryParse(value, NumberStyles.Float, ci, out float num)) return Err("Invalid scrollbar value: " + value);
                sb.value = Mathf.Clamp01(num);
                return OkJson("set_scrollbar", GetPath(go.transform), "\"value\":" + Fmt(sb.value));
            }
            if (action == "select_dropdown" || action == "dropdown")
            {
                if (!TryResolveActiveTarget(target, out var go, out var err)) return err;
                if (!int.TryParse(value, NumberStyles.Integer, ci, out int idx)) return Err("Invalid dropdown index: " + value);
                var comp = (Selectable)go.GetComponent<Dropdown>() ?? (_tmpDropdownType != null ? go.GetComponent(_tmpDropdownType) as Selectable : null);
                if (comp == null || !comp.IsInteractable()) return Err("Dropdown unavailable: " + target);
                var ct = comp.GetType();
                if (!(GetProp(comp, "options") is IList optList) || optList.Count == 0) return Err("Dropdown has no options");
                idx = Mathf.Clamp(idx, 0, optList.Count - 1);
                ct.GetProperty("value")?.SetValue(comp, idx);
                ct.GetMethod("RefreshShownValue")?.Invoke(comp, null);
                return OkJson("select_dropdown", GetPath(go.transform), "\"value\":" + idx + ",\"optionText\":\"" + Esc((GetProp(optList[idx], "text") as string) ?? "") + "\"");
            }
            if (action == "input_text" || action == "input")
            {
                if (!TryResolveActiveTarget(target, out var go, out var err)) return err;
                var comp = (Selectable)go.GetComponent<InputField>() ?? (_tmpInputType != null ? go.GetComponent(_tmpInputType) as Selectable : null);
                if (comp == null) return Err("InputField not found: " + target);
                var ct = comp.GetType();
                if (!comp.IsInteractable() || Convert.ToBoolean(GetProp(comp, "readOnly") ?? false)) return Err("InputField not editable: " + target);
                ct.GetProperty("text")?.SetValue(comp, value);
                string actual = (GetProp(comp, "text") as string) ?? "";
                var endEdit = GetProp(comp, "onEndEdit");
                endEdit?.GetType().GetMethod("Invoke", new[] { typeof(string) })?.Invoke(endEdit, new object[] { actual });
                return OkJson("input_text", GetPath(go.transform), "\"text\":\"" + Esc(actual) + "\"");
            }
            if (action == "scroll")
            {
                GameObject go = FindTarget(target);
                var sr = go != null ? go.GetComponent<ScrollRect>() : FindObjectOfType<ScrollRect>();
                if (sr == null) return Err("ScrollRect not found");
                string axis = ExtractJsonString(json, "axis").ToLowerInvariant();
                string sxStr = ExtractJsonString(json, "scroll_x"), syStr = ExtractJsonString(json, "scroll_y");
                if (string.IsNullOrEmpty(sxStr) && string.IsNullOrEmpty(syStr) && !string.IsNullOrEmpty(value))
                {
                    if (value.Contains(",")) { var p = value.Split(','); if (p.Length >= 2) { sxStr = p[0].Trim(); syStr = p[1].Trim(); } }
                    else if (axis == "horizontal" || axis == "x") sxStr = value;
                    else syStr = value;
                }
                if (float.TryParse(sxStr, NumberStyles.Float, ci, out float sx)) sr.horizontalNormalizedPosition = Mathf.Clamp01(sx);
                if (float.TryParse(syStr, NumberStyles.Float, ci, out float sy)) sr.verticalNormalizedPosition = Mathf.Clamp01(sy);
                return OkJson("scroll", GetPath(sr.transform), "\"horizontalNormalizedPosition\":" + Fmt(sr.horizontalNormalizedPosition, "F3") + ",\"verticalNormalizedPosition\":" + Fmt(sr.verticalNormalizedPosition, "F3"));
            }
            if (action == "hover")
            {
                if (!TryResolveActiveTarget(target, out var go, out var err)) return err;
                var es = EventSystem.current;
                if (es == null) return Err("No EventSystem.current");
                Vector2 pos = GetCenterScreenPos(go);
                bool exit = string.Equals(value, "exit", StringComparison.OrdinalIgnoreCase);
                if (!exit && Screen.width > 0 && Screen.height > 0) MoveGameViewCursor?.Invoke(pos.x / Screen.width, 1f - (pos.y / Screen.height));
                var ptr = new PointerEventData(es) { position = pos };
                if (exit) Exec(go, ptr, ExecuteEvents.pointerExitHandler);
                else Exec(go, ptr, ExecuteEvents.pointerEnterHandler);
                return OkJson("hover", GetPath(go.transform), "\"mode\":\"" + (exit ? "exit" : "enter") + "\"");
            }
            if (action == "drag")
            {
                if (!TryResolveActiveTarget(target, out var srcGo, out var err)) return err;
                var es = EventSystem.current;
                if (es == null) return Err("No EventSystem.current");
                Vector2 srcPos = GetCenterScreenPos(srcGo);
                GameObject destGo = !string.IsNullOrEmpty(value) ? FindTarget(value) : null;
                Vector2 destPos = ResolveDragDest(srcPos, value, destGo != null ? (Vector2?)GetCenterScreenPos(destGo) : null), midPos = (srcPos + destPos) * 0.5f;
                var ptr = new PointerEventData(es) { position = srcPos, pressPosition = srcPos, button = PointerEventData.InputButton.Left, pointerDrag = srcGo };
                Exec(srcGo, ptr, ExecuteEvents.pointerEnterHandler); Exec(srcGo, ptr, ExecuteEvents.pointerDownHandler);
                Exec(srcGo, ptr, ExecuteEvents.initializePotentialDrag); Exec(srcGo, ptr, ExecuteEvents.beginDragHandler);
                ptr.delta = midPos - srcPos; ptr.position = midPos; Exec(srcGo, ptr, ExecuteEvents.dragHandler);
                ptr.delta = destPos - midPos; ptr.position = destPos; Exec(srcGo, ptr, ExecuteEvents.dragHandler);
                if (destGo != null) Exec(destGo, ptr, ExecuteEvents.dropHandler);
                Exec(srcGo, ptr, ExecuteEvents.endDragHandler); Exec(srcGo, ptr, ExecuteEvents.pointerUpHandler); Exec(srcGo, ptr, ExecuteEvents.pointerExitHandler);
                return OkJson("drag", GetPath(srcGo.transform), "\"dest\":\"" + Esc(destGo != null ? GetPath(destGo.transform) : value) + "\"");
            }
            if (action == "hotkey")
            {
                if (string.IsNullOrEmpty(value)) return Err("hotkey requires value (KeyCode name, e.g. Escape, I, Tab)");
                bool dispatched = TryDispatchInputSystemKey(value);
                var es = EventSystem.current;
                GameObject go = es != null ? (!string.IsNullOrEmpty(target) ? FindTarget(target) : es.currentSelectedGameObject) : null;
                if (go != null)
                {
                    string k = value.ToLowerInvariant();
                    if (k == "escape" || k == "cancel") { Exec(go, new BaseEventData(es), ExecuteEvents.cancelHandler); dispatched = true; }
                    else if (k == "return" || k == "enter" || k == "space" || k == "submit") { Exec(go, new BaseEventData(es), ExecuteEvents.submitHandler); dispatched = true; }
                }
                return OkJson("hotkey", null, "\"key\":\"" + Esc(value) + "\",\"dispatched\":" + BoolJson(dispatched));
            }
            if (action == "invoke")
            {
                if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(value)) return Err("invoke requires target (component type) and value (method name)");
                Type compType = FindType(target);
                var obj = compType != null ? FindObjectOfType(compType) : null;
                var method = obj != null ? compType.GetMethod(value, AnyInst, null, Type.EmptyTypes, null) : null;
                if (method == null) return Err("Method not found: " + target + "." + value);
                method.Invoke(obj, null);
                return OkJson("invoke", target, "\"value\":\"" + Esc(value) + "\"");
            }
            return Err("Unsupported action: " + action);
        }

        private static bool TryDispatchInputSystemKey(string keyName)
        {
            try
            {
                if (!_inputSysInit)
                {
                    _inputSysInit = true;
                    _kbType = FindType("UnityEngine.InputSystem.Keyboard");
                    _ksType = FindType("UnityEngine.InputSystem.LowLevel.KeyboardState");
                    _keyEnum = FindType("UnityEngine.InputSystem.Key");
                    Type isType = FindType("UnityEngine.InputSystem.InputSystem");
                    _kbCurrentProp = _kbType?.GetProperty("current", PubStat);
                    _queueStateGen = _ksType != null ? isType?.GetMethod("QueueStateEvent")?.MakeGenericMethod(_ksType) : null;
                    _inputSysUpdate = isType?.GetMethod("Update", PubStat, null, Type.EmptyTypes, null);
                }
                object kb = _kbCurrentProp?.GetValue(null);
                if (kb == null || _queueStateGen == null || _keyEnum == null) return false;
                var arr = Array.CreateInstance(_keyEnum, 1);
                arr.SetValue(Enum.Parse(_keyEnum, keyName, true), 0);
                _queueStateGen.Invoke(null, new object[] { kb, Activator.CreateInstance(_ksType, new object[] { arr }), -1.0 });
                _inputSysUpdate?.Invoke(null, null);
                _queueStateGen.Invoke(null, new object[] { kb, Activator.CreateInstance(_ksType, new object[] { Array.CreateInstance(_keyEnum, 0) }), -1.0 });
                _inputSysUpdate?.Invoke(null, null);
                return true;
            }
            catch { return false; }
        }

        private static Vector2 GetCenterScreenPos(GameObject go)
        {
            var rt = go.GetComponent<RectTransform>();
            if (rt == null) return Vector2.zero;
            var canvas = go.GetComponentInParent<Canvas>();
            Rect r = GetScreenRect(rt, canvas != null ? canvas.rootCanvas : null);
            return new Vector2(r.x + r.width * 0.5f, Screen.height - (r.y + r.height * 0.5f));
        }

        private static GameObject FindTarget(string target)
        {
            if (string.IsNullOrEmpty(target)) return null;
            if (int.TryParse(target, out int id))
            {
                foreach (var c in FindObjectsOfType<Canvas>())
                    if (c.isRootCanvas && FindInTreeById(c.transform, id) is GameObject f) return f;
                return null;
            }
            var parts = target.Split('/');
            foreach (var c in FindObjectsOfType<Canvas>())
            {
                if (!c.isRootCanvas || c.name != parts[0]) continue;
                Transform cur = c.transform;
                for (int d = 1; d < parts.Length && cur != null; d++)
                {
                    ParseSegmentIndex(parts[d], out string seg, out int wantIdx);
                    Transform matched = null;
                    for (int i = 0, seen = 0; i < cur.childCount; i++)
                        if (cur.GetChild(i).name == seg && seen++ == wantIdx) { matched = cur.GetChild(i); break; }
                    cur = matched;
                }
                if (cur != null) return cur.gameObject;
            }
            return GameObject.Find(target);
        }

        private static GameObject FindInTreeById(Transform t, int id)
        {
            if (t.gameObject.GetInstanceID() == id) return t.gameObject;
            for (int i = 0; i < t.childCount; i++) if (FindInTreeById(t.GetChild(i), id) is GameObject r) return r;
            return null;
        }

        private static string GetPath(Transform t)
        {
            var parts = new List<string>();
            for (; t != null; t = t.parent)
            {
                string seg = t.name;
                if (t.parent != null)
                {
                    int same = 0, myIdx = 0;
                    for (int i = 0; i < t.parent.childCount; i++)
                        if (t.parent.GetChild(i).name == t.name) { if (t.parent.GetChild(i) == t) myIdx = same; same++; }
                    if (same > 1) seg += "[" + myIdx + "]";
                }
                parts.Add(seg);
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static string ExtractJsonString(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return "";
            string pat = "\"" + key + "\"";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            int colon = idx >= 0 ? json.IndexOf(':', idx + pat.Length) : -1;
            int q1 = colon >= 0 ? json.IndexOf('"', colon + 1) : -1;
            if (q1 < 0) return "";
            int q2 = q1 + 1;
            while (q2 < json.Length && !(json[q2] == '"' && json[q2 - 1] != '\\')) q2++;
            return q2 < json.Length
                ? json.Substring(q1 + 1, q2 - q1 - 1).Replace("\\\"", "\"").Replace("\\\\", "\\").Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t")
                : "";
        }

        private static string Esc(string s) =>
            string.IsNullOrEmpty(s) ? "" : s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
    }
}
