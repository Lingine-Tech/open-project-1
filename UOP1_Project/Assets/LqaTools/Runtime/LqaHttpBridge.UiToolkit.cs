#if UNITY_2021_2_OR_NEWER
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.UIElements;

namespace LqaTools.Runtime
{
    public partial class LqaHttpBridge
    {
        [Flags] private enum UitkInputFlags { None = 0, Click = 1, Pointer = 2, Mouse = 4, Submit = 8, Hover = 16, Move = 32 }
        private struct UitkChoicesTrait { public PropertyInfo ChoicesProp, IndexProp, ValueProp; public bool Valid => ChoicesProp != null && IndexProp != null; }
        private struct UitkProfile { public string Role, Handler; public string[] Capabilities; public UitkInputFlags InputFlags; public bool IsInteractive, IsAtomic; }

        private static bool _uitkReflInit;
        private static FieldInfo _cehRegistryField, _regCallbacksField, _regBubbleField, _regTrickleField, _dynCallbacksField;
        private static FieldInfo _cbListField, _cbArrayField, _cbCountField, _clickableClickedField, _clickableClickedEvtField;
        private static Dictionary<long, UitkInputFlags> _eventFlagMap;
        private static readonly Dictionary<Type, FieldInfo> _functorEventIdCache = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, FieldInfo> _functorCbCache = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, UitkChoicesTrait> _choicesTraitCache = new Dictionary<Type, UitkChoicesTrait>();
        private static readonly Dictionary<Type, PropertyInfo> _labelPropCache = new Dictionary<Type, PropertyInfo>();

        private static void EnsureUitkReflection()
        {
            if (_uitkReflInit) return;
            _uitkReflInit = true;
            _cehRegistryField = typeof(CallbackEventHandler).GetField("m_CallbackRegistry", AnyInst);
            if (_cehRegistryField != null)
            {
                Type regType = _cehRegistryField.FieldType;
                _regCallbacksField = regType.GetField("m_Callbacks", AnyInst);
                Type cbListType = _regCallbacksField?.FieldType;
                if (cbListType == null)
                {
                    _regBubbleField = regType.GetField("m_BubbleUpCallbacks", AnyInst);
                    _regTrickleField = regType.GetField("m_TrickleDownCallbacks", AnyInst);
                    _dynCallbacksField = (_regBubbleField ?? _regTrickleField)?.FieldType.GetField("m_Callbacks", AnyInst);
                    cbListType = _dynCallbacksField?.FieldType;
                }
                if (cbListType != null)
                {
                    _cbListField = cbListType.GetField("m_List", AnyInst);
                    _cbArrayField = cbListType.GetField("m_Array", AnyInst);
                    _cbCountField = cbListType.GetField("m_Count", AnyInst);
                }
            }
            _clickableClickedField = typeof(Clickable).GetField("clicked", AnyInst);
            _clickableClickedEvtField = typeof(Clickable).GetField("clickedWithEventInfo", AnyInst);
            _eventFlagMap = new Dictionary<long, UitkInputFlags>(10)
            {
                [ClickEvent.TypeId()] = UitkInputFlags.Click,
                [PointerDownEvent.TypeId()] = UitkInputFlags.Pointer, [PointerUpEvent.TypeId()] = UitkInputFlags.Pointer,
                [MouseDownEvent.TypeId()] = UitkInputFlags.Mouse, [MouseUpEvent.TypeId()] = UitkInputFlags.Mouse,
                [NavigationSubmitEvent.TypeId()] = UitkInputFlags.Submit,
                [PointerEnterEvent.TypeId()] = UitkInputFlags.Hover, [MouseEnterEvent.TypeId()] = UitkInputFlags.Hover,
                [PointerMoveEvent.TypeId()] = UitkInputFlags.Move, [MouseMoveEvent.TypeId()] = UitkInputFlags.Move,
            };
        }

        private static void SendPooled<T>(VisualElement ve) where T : EventBase<T>, new()
        {
            using (var e = EventBase<T>.GetPooled()) { e.target = ve; ve.SendEvent(e); }
        }

        private static void CollectDelegateMethods(Delegate del, HashSet<string> acc)
        {
            if (del == null) return;
            foreach (var d in del.GetInvocationList())
            {
                if (d.Target is Clickable cl)
                {
                    CollectDelegateMethods(_clickableClickedField?.GetValue(cl) as Delegate, acc);
                    CollectDelegateMethods(_clickableClickedEvtField?.GetValue(cl) as Delegate, acc);
                    continue;
                }
                var m = d.Method;
                if (m == null) continue;
                string dt = m.DeclaringType?.FullName ?? "";
                if (!dt.StartsWith("UnityEngine.UIElements.")) acc.Add(string.IsNullOrEmpty(dt) ? m.Name : dt + "." + m.Name);
            }
        }

        private static void InspectCallbackList(object cbList, ref UitkInputFlags result, ref HashSet<string> methods)
        {
            if (cbList == null || !((_cbListField ?? _cbArrayField)?.GetValue(cbList) is IList items)) return;
            int count = _cbListField != null ? items.Count : (_cbCountField != null ? (int)_cbCountField.GetValue(cbList) : items.Count);
            for (int i = 0; i < count && i < items.Count; i++)
            {
                object functor = items[i];
                if (functor == null) continue;
                Type ft = functor.GetType();
                if (!_functorEventIdCache.TryGetValue(ft, out FieldInfo idField))
                {
                    for (Type cur = ft; cur != null && idField == null; cur = cur.BaseType)
                        idField = cur.GetField("m_EventTypeId", AnyInst) ?? cur.GetField("eventTypeId", AnyInst);
                    FieldInfo cbF = null;
                    for (Type cur = ft; cur != null && cbF == null; cur = cur.BaseType) cbF = cur.GetField("m_Callback", AnyInst);
                    _functorEventIdCache[ft] = idField;
                    _functorCbCache[ft] = cbF;
                }
                if (idField == null || !_eventFlagMap.TryGetValue((long)idField.GetValue(functor), out var flag)) continue;
                result |= flag;
                if (_functorCbCache.TryGetValue(ft, out FieldInfo cbField) && cbField != null)
                    CollectDelegateMethods(cbField.GetValue(functor) as Delegate, methods ?? (methods = new HashSet<string>()));
            }
        }

        private static UitkInputFlags InspectInputCallbacks(VisualElement ve, out string handlerSig)
        {
            handlerSig = "";
            EnsureUitkReflection();
            object reg = _cehRegistryField?.GetValue(ve);
            if (reg == null) return UitkInputFlags.None;
            UitkInputFlags result = UitkInputFlags.None;
            HashSet<string> methods = null;
            if (_regCallbacksField != null) InspectCallbackList(_regCallbacksField.GetValue(reg), ref result, ref methods);
            else if (_dynCallbacksField != null)
            {
                if (_regBubbleField?.GetValue(reg) is object b) InspectCallbackList(_dynCallbacksField.GetValue(b), ref result, ref methods);
                if (_regTrickleField?.GetValue(reg) is object tr) InspectCallbackList(_dynCallbacksField.GetValue(tr), ref result, ref methods);
            }
            if (methods != null && methods.Count > 0) { var s = new List<string>(methods); s.Sort(StringComparer.Ordinal); handlerSig = string.Join(";", s); }
            return result;
        }

        private static UitkChoicesTrait GetChoicesTrait(Type t)
        {
            if (!_choicesTraitCache.TryGetValue(t, out var trait))
            {
                const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public;
                var choices = t.GetProperty("choices", bf);
                var index = t.GetProperty("index", bf);
                if (choices != null && typeof(IList).IsAssignableFrom(choices.PropertyType) && index != null && index.PropertyType == typeof(int) && index.CanWrite)
                    trait = new UitkChoicesTrait { ChoicesProp = choices, IndexProp = index, ValueProp = t.GetProperty("value", bf) };
                _choicesTraitCache[t] = trait;
            }
            return trait;
        }

        private static bool TryReadRange(VisualElement ve, out float value, out float min, out float max, out bool whole)
        {
            if (ve is BaseSlider<float> sf) { value = sf.value; min = sf.lowValue; max = sf.highValue; whole = false; return true; }
            if (ve is BaseSlider<int> si) { value = si.value; min = si.lowValue; max = si.highValue; whole = true; return true; }
            if (ve is Scroller sc) { value = sc.value; min = sc.lowValue; max = sc.highValue; whole = false; return true; }
            value = min = max = 0f; whole = false; return false;
        }

        private static bool TryWriteRange(VisualElement ve, float num, bool raw, out float written)
        {
            if (ve is BaseSlider<float> sf) { written = sf.value = raw ? Mathf.Clamp(num, sf.lowValue, sf.highValue) : Mathf.Lerp(sf.lowValue, sf.highValue, Mathf.Clamp01(num)); return true; }
            if (ve is BaseSlider<int> si) { written = si.value = raw ? Mathf.Clamp(Mathf.RoundToInt(num), si.lowValue, si.highValue) : Mathf.RoundToInt(Mathf.Lerp(si.lowValue, si.highValue, Mathf.Clamp01(num))); return true; }
            if (ve is Scroller sc) { written = sc.value = raw ? Mathf.Clamp(num, sc.lowValue, sc.highValue) : Mathf.Lerp(sc.lowValue, sc.highValue, Mathf.Clamp01(num)); return true; }
            written = 0f; return false;
        }

        private static void GetScrollMax(ScrollView sv, out float maxX, out float maxY)
        {
            Rect c = sv.contentContainer.worldBound, vp = sv.contentViewport.worldBound;
            maxX = Mathf.Max(0f, c.width - vp.width);
            maxY = Mathf.Max(0f, c.height - vp.height);
        }

        private static UitkProfile InspectUitkProfile(VisualElement ve)
        {
            if (ve is INotifyValueChanged<bool>) return new UitkProfile { Role = "toggle", Capabilities = new[] { "toggle", "value_bool" }, IsInteractive = true, IsAtomic = true };
            if (ve is BaseSlider<float> || ve is BaseSlider<int>) return new UitkProfile { Role = "slider", Capabilities = new[] { "range", "value_number" }, IsInteractive = true, IsAtomic = true };
            if (GetChoicesTrait(ve.GetType()).Valid) return new UitkProfile { Role = "dropdown", Capabilities = new[] { "choices", "value_enum" }, IsInteractive = true, IsAtomic = true };
            if (ve is TextInputBaseField<string>) return new UitkProfile { Role = "input", Capabilities = new[] { "text_input", "value_string" }, IsInteractive = true, IsAtomic = true };
            if (ve is ScrollView) return new UitkProfile { Role = "scroll", Capabilities = new[] { "scroll" }, IsInteractive = true };
            if (ve is Scroller) return new UitkProfile { Role = "scrollbar", Capabilities = new[] { "range", "scroll" }, IsInteractive = true, IsAtomic = true };

            UitkInputFlags inFlags = InspectInputCallbacks(ve, out string handlerSig);
            if (inFlags != UitkInputFlags.None && ve.pickingMode == PickingMode.Position)
            {
                var caps = new List<string>(3);
                if ((inFlags & (UitkInputFlags.Click | UitkInputFlags.Pointer | UitkInputFlags.Mouse | UitkInputFlags.Submit)) != 0) caps.Add("click");
                if ((inFlags & UitkInputFlags.Hover) != 0) caps.Add("hover");
                if ((inFlags & (UitkInputFlags.Pointer | UitkInputFlags.Move)) == (UitkInputFlags.Pointer | UitkInputFlags.Move)) caps.Add("drag");
                string role = ve is Button ? "button" : (caps.Contains("click") ? "clickable" : (caps.Contains("drag") ? "draggable" : "hoverable"));
                return new UitkProfile { Role = role, Capabilities = caps.ToArray(), Handler = handlerSig, InputFlags = inFlags, IsInteractive = true };
            }
            return new UitkProfile { Role = ve is TextElement ? "text" : "container", Capabilities = Array.Empty<string>() };
        }

        partial void AppendUiToolkitTree(bool visibleOnly, StringBuilder sb, ref bool first)
        {
            foreach (var doc in FindObjectsOfType<UIDocument>())
                if (doc != null && doc.enabled && doc.gameObject.activeInHierarchy && doc.rootVisualElement?.panel != null)
                    TraverseVisualElement(doc.rootVisualElement, "UITK/" + doc.gameObject.name, visibleOnly, sb, ref first);
        }

        private void TraverseVisualElement(VisualElement ve, string curPath, bool visibleOnly, StringBuilder sb, ref bool first)
        {
            if (ve == null) return;
            var rs = ve.resolvedStyle;
            if (visibleOnly && (rs.display == DisplayStyle.None || rs.visibility != Visibility.Visible || rs.opacity <= 0.01f)) return;

            UitkProfile prof = InspectUitkProfile(ve);
            string textVal = ExtractUitkText(ve);
            if (prof.IsInteractive || !string.IsNullOrEmpty(textVal))
            {
                Rect wb = ve.worldBound, pb = ve.panel.visualTree.worldBound;
                float sx = pb.width > 0.5f ? Screen.width / pb.width : 1f, sy = pb.height > 0.5f ? Screen.height / pb.height : 1f;
                Rect sr = new Rect(wb.x * sx, wb.y * sy, wb.width * sx, wb.height * sy);
                bool onScreen = wb.width > 0.5f && wb.height > 0.5f && rs.display != DisplayStyle.None
                    && rs.visibility == Visibility.Visible && rs.opacity > 0.01f
                    && wb.xMax > 0 && wb.xMin < pb.width && wb.yMax > 0 && wb.yMin < pb.height;
                if (!visibleOnly || onScreen)
                {
                    if (prof.IsInteractive && string.IsNullOrEmpty(textVal)) textVal = CollectUitkChildText(ve);
                    AppendElementJson(sb, ref first, ve.GetHashCode(), curPath, GetUitkSegment(ve), prof.Role,
                        prof.Handler, onScreen, prof.IsInteractive && ve.enabledInHierarchy,
                        prof.IsInteractive && onScreen ? DetectUitkOcclusion(ve, wb) : "",
                        textVal, "", "", sr, BuildUitkMetaJson(ve, prof.Role), prof.Capabilities);
                }
            }
            if (!prof.IsAtomic && ve.childCount > 0)
            {
                var segs = IndexedChildSegments(ve.childCount, i => GetUitkSegment(ve[i]));
                for (int i = 0; i < segs.Length; i++)
                    TraverseVisualElement(ve[i], curPath + "/" + segs[i], visibleOnly, sb, ref first);
            }
        }

        private static string GetUitkSegment(VisualElement ve) => string.IsNullOrEmpty(ve.name) ? ve.GetType().Name : ve.name;

        private static string ExtractUitkText(VisualElement ve)
        {
            if (ve is TextInputBaseField<string> tif) return tif.value ?? "";
            var ct = GetChoicesTrait(ve.GetType());
            if (ct.Valid && ct.ValueProp != null) return ct.ValueProp.GetValue(ve)?.ToString() ?? "";
            if (ve is TextElement te) return te.text ?? "";
            Type t = ve.GetType();
            if (!_labelPropCache.TryGetValue(t, out PropertyInfo lp))
            {
                lp = t.GetProperty("label", BindingFlags.Instance | BindingFlags.Public);
                _labelPropCache[t] = (lp != null && lp.PropertyType == typeof(string)) ? lp : null;
            }
            return _labelPropCache[t]?.GetValue(ve) as string ?? "";
        }

        private static string CollectUitkChildText(VisualElement root)
        {
            var acc = new List<string>();
            CollectUitkChildTextRec(root, root, acc);
            return string.Join(" ", acc).Trim();
        }

        private static void CollectUitkChildTextRec(VisualElement cur, VisualElement root, List<string> acc)
        {
            for (int i = 0; i < cur.childCount; i++)
            {
                var child = cur[i];
                if (child.resolvedStyle.display == DisplayStyle.None || (child != root && InspectUitkProfile(child).IsInteractive)) continue;
                if (child is TextElement te && !string.IsNullOrEmpty(te.text)) acc.Add(te.text.Trim());
                CollectUitkChildTextRec(child, root, acc);
            }
        }

        private static string DetectUitkOcclusion(VisualElement ve, Rect wb)
        {
            var top = ve.panel?.Pick(wb.center);
            return (top == null || top == ve || ve.Contains(top) || top.Contains(ve)) ? "" : GetUitkSegment(top);
        }

        private static string BuildUitkMetaJson(VisualElement ve, string role)
        {
            if (role == "toggle" && ve is INotifyValueChanged<bool> bv) return "{\"isOn\":" + BoolJson(bv.value) + "}";
            if ((role == "slider" || role == "scrollbar") && TryReadRange(ve, out float val, out float min, out float max, out bool whole))
            {
                float norm = (max - min) > 1e-5f ? Mathf.Clamp01((val - min) / (max - min)) : 0f;
                return role == "scrollbar" ? "{\"value\":" + Fmt(norm) + "}" : FormatRangeMeta(val, norm, min, max, whole);
            }
            if (role == "dropdown" && GetChoicesTrait(ve.GetType()) is UitkChoicesTrait ct && ct.Valid)
                return FormatDropdownMeta((int)ct.IndexProp.GetValue(ve), ct.ChoicesProp.GetValue(ve) as IList, o => o?.ToString() ?? "");
            if (role == "input" && ve is TextInputBaseField<string> tif) return FormatInputMeta(tif.value, tif.isReadOnly, tif.maxLength);
            if (role == "scroll" && ve is ScrollView sv)
            {
                GetScrollMax(sv, out float maxX, out float maxY);
                bool canX = maxX > 1f, canY = maxY > 1f;
                return FormatScrollMeta(canX, canY, canX, canY, canX ? Mathf.Clamp01(sv.scrollOffset.x / maxX) : 0f, canY ? Mathf.Clamp01(1f - (sv.scrollOffset.y / maxY)) : 1f);
            }
            return "";
        }

        private static VisualElement FindUitkElement(string targetPath)
        {
            if (string.IsNullOrEmpty(targetPath) || !targetPath.StartsWith("UITK/")) return null;
            var parts = targetPath.Split('/');
            if (parts.Length < 2) return null;
            foreach (var doc in FindObjectsOfType<UIDocument>())
            {
                if (doc == null || !doc.enabled || !doc.gameObject.activeInHierarchy || doc.gameObject.name != parts[1] || doc.rootVisualElement == null) continue;
                var cur = doc.rootVisualElement;
                for (int d = 2; d < parts.Length && cur != null; d++)
                {
                    ParseSegmentIndex(parts[d], out string seg, out int wantIdx);
                    VisualElement matched = null;
                    for (int i = 0, seen = 0; i < cur.childCount; i++)
                        if (GetUitkSegment(cur[i]) == seg && seen++ == wantIdx) { matched = cur[i]; break; }
                    cur = matched;
                }
                if (cur != null) return cur;
            }
            return null;
        }

        private static void DispatchUitkActivation(VisualElement ve)
        {
            UitkInputFlags flags = InspectInputCallbacks(ve, out _);
            if ((flags & UitkInputFlags.Click) != 0) SendPooled<ClickEvent>(ve);
            else if ((flags & UitkInputFlags.Submit) != 0) SendPooled<NavigationSubmitEvent>(ve);
            else if ((flags & UitkInputFlags.Pointer) != 0) { SendPooled<PointerDownEvent>(ve); SendPooled<PointerUpEvent>(ve); }
            else if ((flags & UitkInputFlags.Mouse) != 0) { SendPooled<MouseDownEvent>(ve); SendPooled<MouseUpEvent>(ve); }
            else SendPooled<ClickEvent>(ve);
        }

        partial void TryExecuteUiToolkitAction(string action, string target, string value, string json, ref string response)
        {
            if (string.IsNullOrEmpty(target) || !target.StartsWith("UITK/")) return;
            var ve = FindUitkElement(target);
            if (ve == null) { response = Err("UITK element not found: " + target); return; }
            if (!ve.enabledInHierarchy) { response = Err("UITK element disabled: " + target); return; }
            var ci = CultureInfo.InvariantCulture;

            if (action == "click") { DispatchUitkActivation(ve); response = OkJson("click", target); }
            else if (action == "toggle")
            {
                if (!(ve is INotifyValueChanged<bool> bv)) { response = Err("UITK bool control not found: " + target); return; }
                bv.value = ParseToggle(value, bv.value);
                response = OkJson("toggle", target, "\"isOn\":" + BoolJson(bv.value));
            }
            else if (action == "set_slider" || action == "slider" || action == "set_scrollbar" || action == "scrollbar")
            {
                if (!float.TryParse(value, NumberStyles.Float, ci, out float num)) { response = Err("Invalid range value: " + value); return; }
                if (!TryWriteRange(ve, num, ExtractJsonString(json, "mode").ToLowerInvariant() == "raw", out float written)) { response = Err("UITK range control not found: " + target); return; }
                response = OkJson((action == "set_scrollbar" || action == "scrollbar") ? "set_scrollbar" : "set_slider", target, "\"value\":" + Fmt(written));
            }
            else if (action == "select_dropdown" || action == "dropdown")
            {
                var ct = GetChoicesTrait(ve.GetType());
                if (!ct.Valid) { response = Err("UITK choices control not found: " + target); return; }
                if (!int.TryParse(value, NumberStyles.Integer, ci, out int idx)) { response = Err("Invalid choice index: " + value); return; }
                if (!(ct.ChoicesProp.GetValue(ve) is IList choices) || choices.Count == 0) { response = Err("Control has no choices"); return; }
                idx = Mathf.Clamp(idx, 0, choices.Count - 1);
                ct.IndexProp.SetValue(ve, idx);
                response = OkJson("select_dropdown", target, "\"value\":" + idx + ",\"optionText\":\"" + Esc(ct.ValueProp?.GetValue(ve)?.ToString() ?? "") + "\"");
            }
            else if (action == "input_text" || action == "input")
            {
                if (!(ve is TextInputBaseField<string> tif)) { response = Err("UITK text input not found: " + target); return; }
                if (tif.isReadOnly) { response = Err("UITK text input is readOnly: " + target); return; }
                tif.value = value;
                response = OkJson("input_text", target, "\"text\":\"" + Esc(tif.value ?? "") + "\"");
            }
            else if (action == "scroll")
            {
                if (!(ve is ScrollView sv)) { response = Err("UITK ScrollView not found: " + target); return; }
                GetScrollMax(sv, out float maxX, out float maxY);
                if (float.TryParse(value, NumberStyles.Float, ci, out float norm))
                {
                    string axis = ExtractJsonString(json, "axis").ToLowerInvariant();
                    var off = sv.scrollOffset;
                    norm = Mathf.Clamp01(norm);
                    if (axis == "horizontal" || axis == "x") off.x = norm * maxX; else off.y = (1f - norm) * maxY;
                    sv.scrollOffset = off;
                }
                response = OkJson("scroll", target);
            }
            else if (action == "hover")
            {
                bool exit = string.Equals(value, "exit", StringComparison.OrdinalIgnoreCase);
                if (exit) { SendPooled<PointerLeaveEvent>(ve); SendPooled<MouseLeaveEvent>(ve); }
                else { SendPooled<PointerEnterEvent>(ve); SendPooled<MouseEnterEvent>(ve); }
                response = OkJson("hover", target, "\"mode\":\"" + (exit ? "exit" : "enter") + "\"");
            }
            else if (action == "drag")
            {
                Vector2 srcPos = ve.worldBound.center;
                var destVe = !string.IsNullOrEmpty(value) ? FindUitkElement(value) : null;
                Vector2 destPos = ResolveDragDest(srcPos, value, destVe != null ? (Vector2?)destVe.worldBound.center : null);
                using (var pd = PointerDownEvent.GetPooled(new Event { type = EventType.MouseDown, mousePosition = srcPos, button = 0 })) { pd.target = ve; ve.SendEvent(pd); }
                VisualElement recv = ve.panel?.Pick(srcPos) ?? ve;
                using (var pm = PointerMoveEvent.GetPooled(new Event { type = EventType.MouseDrag, mousePosition = destPos, button = 0 })) { pm.target = recv; recv.SendEvent(pm); }
                using (var pu = PointerUpEvent.GetPooled(new Event { type = EventType.MouseUp, mousePosition = destPos, button = 0 })) { pu.target = recv; recv.SendEvent(pu); }
                response = OkJson("drag", target, "\"dest\":\"" + Esc(value) + "\"");
            }
            else if (action == "hotkey")
            {
                if (!Enum.TryParse(value, true, out KeyCode kc)) { response = Err("Invalid KeyCode: " + value); return; }
                using (var kd = KeyDownEvent.GetPooled('\0', kc, EventModifiers.None)) { kd.target = ve; ve.SendEvent(kd); }
                using (var ku = KeyUpEvent.GetPooled('\0', kc, EventModifiers.None)) { ku.target = ve; ve.SendEvent(ku); }
                response = OkJson("hotkey", target, "\"key\":\"" + Esc(value) + "\"");
            }
            else response = Err("Unsupported UITK action: " + action);
        }
    }
}
#endif
