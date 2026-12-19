using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using MelonLoader;
using ModSettingsHub.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

[assembly: MelonInfo(typeof(GraffitiUndo.GraffitiUndoMod), "GraffitiUndo", "0.3.1", "XingMang")]
[assembly: MelonGame("gogh Japan", "gogh")]

namespace GraffitiUndo
{
    /// <summary>
    /// 画布（涂鸦）撤回 mod —— v0.3.1：Ctrl+Z 撤回上一笔；本机精确回退 + 联机一致（双方装 mod）。
    ///
    /// ==== 挂钩点（反汇编实证，见对话文件 2026-10-13）====
    ///  · 本机鼠标绘制：`GraffitiTextureRenderer.<Start>b__30_0(GraffitiLocalDrawingData)`（0x12406C0）
    ///      在 `isFirstSegmentOfStroke==1`（Down 置位、首个 DrawLineBlit 后清零）那一刻快照
    ///      ⇒ 每笔恰好一次、且 RT 尚未被本笔改变（比"Phase==Down"更准，去掉"点了没画"的空快照）。
    ///  · 接收/权威落笔：`RoomItemGraffitiDrawer.DrawGraffitiStroke(data,userId,mat)`（0x11F84C0）每笔一次 ⇒ 也快照。
    ///    （两者合起来 = 画布上"每一次变化"前都留一份快照；每台机器的栈因此都与画布历史对齐。）
    ///  注：整图同步（ApplyTile，0x11FA080）会**整片覆盖**画布，但本 mod 不在那时清栈——因为撤回触发的
    ///      "整图再同步"后，客端剩余快照仍与房主一致，清栈反而会破坏客端的多步撤回；进/出画布场景时清栈已足够。
    ///
    /// ==== 撤回 ====
    ///  · 本机：把快照 Blit 回 rtA+rtB（无论 useA 指向哪都一致）→ 位图级精确回退；再清 mask、标记未保存。
    ///  · 联机一致（Stage 2）：协议里**没有"删笔"消息**、客端只在同步态(2/3)收整图、房主也无法把 Live 客端推回同步态，
    ///    所以"房主单方面重推"对已 Live 的客端无效。可行做法 = **mod↔mod 通道**（借用 NetworkMessageType.TimerFocusFinish=17 的静默载波）：
    ///      房主端 Ctrl+Z → 回退本机整图 + 广播 `resync`；
    ///      其他装 mod 的端收到 `resync` → 调自己的 `GraffitiSyncClientFlow.RequestSync()` 走**游戏原生整图同步**
    ///      （房主用回退后的 RT 生成整图）→ 客端覆盖式 ApplyTile ⇒ 抹除传播到各端。
    ///      非房主端 Ctrl+Z → **只**广播 `undoreq`（不自行回退），由房主端回退后整图同步回来。
    ///    ★ 前提：房主与客端**都装本 mod**；只要有一端没装，联机一致不成立（只能本机回退）。
    ///
    /// 作者 XingMang；mod 名不带 gogh。
    /// </summary>
    public partial class GraffitiUndoMod : MelonMod
    {
        private const string Tag = "[GraffitiUndo] ";
        private const int MaxSnapshots = 24;   // 24 × 1439×810×4B ≈ 112MB

        // renderer 字段偏移（dump.cs:107771）
        private const int OFF_RT_A = 0x98, OFF_RT_B = 0xA0, OFF_MASK_A = 0xA8, OFF_MASK_B = 0xB0, OFF_USE_A = 0xB8;
        // manager 字段偏移（dump.cs:95860；有同名公开属性，优先属性）
        private const int MOFF_RT_A = 0x10, MOFF_RT_B = 0x18, MOFF_MASK_A = 0x20, MOFF_MASK_B = 0x28, MOFF_USE_A = 0x30;
        // drawer._renderTextureManager（dump.cs:95836）
        private const int OFF_DRAWER_MANAGER = 0x10;
        // GraffitiTextureRenderer.isFirstSegmentOfStroke（dump.cs:107801）
        private const int OFF_FIRST_SEG = 0xE1;
        // RoomItemObjectGraffityApplier._storageManager（dump.cs:61410）
        private const int OFF_APPLIER_STORAGE = 0xD0;

        private static HarmonyLib.Harmony _h;
        private static bool _hooked;
        private static Type _rendererType, _drawerType;
        private static MethodInfo _localDrawMI;      // GraffitiTextureRenderer.<Start>b__30_0
        private static MethodInfo _remoteStrokeMI;   // RoomItemGraffitiDrawer.DrawGraffitiStroke
        private static MethodInfo _clearStrokeMaskMI;
        private static MethodInfo _markUnsavedMI;

        private readonly struct Snap
        {
            public readonly RenderTexture tex, rtA, rtB, maskA, maskB;
            public Snap(RenderTexture t, RenderTexture a, RenderTexture b, RenderTexture ma, RenderTexture mb)
            { tex = t; rtA = a; rtB = b; maskA = ma; maskB = mb; }
        }

        private static readonly List<Snap> _stack = new List<Snap>();
        private static bool _inGraffitiLast;

        // Hub 里可改键：画布撤回（默认 Ctrl+Z）
        static readonly HotkeySpec HkUndo = new HotkeySpec("undo", "画布撤回", KeyCode.Z, HotkeyMods.Ctrl);

        public override void OnInitializeMelon()
        {
            try { _h = new HarmonyLib.Harmony("com.xingmang.graffitiodo"); } catch { }
            try { HotkeyStore.Register(new SimpleHotkeys("GraffitiUndo", false, HkUndo)); } catch { }
            MelonLogger.Msg(Tag + "v0.3.1 loaded. 画布里 Ctrl+Z = 撤回上一笔（本机；双方装 mod 时联机一致）。");
        }

        public override void OnUpdate()
        {
            try
            {
                bool inGraffiti = IsInGraffitiScene();
                if (_inGraffitiLast && !inGraffiti) ClearStack();
                _inGraffitiLast = inGraffiti;

                if (!_hooked) TryHook();

                if (inGraffiti && HotkeyStore.Down("GraffitiUndo", HkUndo)) TriggerUndo();

                NetUpdate();
            }
            catch (Exception e) { Warn("OnUpdate: " + e.Message); }
        }

        private static bool IsInGraffitiScene()
        {
            try
            {
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    var s = SceneManager.GetSceneAt(i);
                    if (s.IsValid() && s.isLoaded && s.name == "S_GraffitiModeScene") return true;
                }
            }
            catch { }
            return false;
        }

        // ================================================================
        //  挂钩
        // ================================================================

        private static void TryHook()
        {
            if (_h == null) return;
            try
            {
                if (_rendererType == null) _rendererType = Deps.FindType("GraffitiTextureRenderer");
                if (_drawerType == null) _drawerType = Deps.FindType("RoomItemGraffitiDrawer");

                if (_localDrawMI == null && _rendererType != null)
                    foreach (MethodInfo m in _rendererType.GetMethods(Deps.BF))
                    {
                        if (!m.Name.Contains("b__30_0")) continue;
                        var ps = m.GetParameters();
                        if (ps.Length == 1 && ps[0].ParameterType.Name == "GraffitiLocalDrawingData") { _localDrawMI = m; break; }
                    }

                if (_remoteStrokeMI == null && _drawerType != null)
                    foreach (MethodInfo m in _drawerType.GetMethods(Deps.BF))
                        if (m.Name == "DrawGraffitiStroke" && m.GetParameters().Length == 3) { _remoteStrokeMI = m; break; }

                bool any = false;
                MethodInfo pLocal = typeof(GraffitiUndoMod).GetMethod(nameof(OnLocalDraw), BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo pRemote = typeof(GraffitiUndoMod).GetMethod(nameof(OnRemoteStroke), BindingFlags.Static | BindingFlags.NonPublic);

                if (_localDrawMI != null && !IsPatched(_localDrawMI)) { _h.Patch(_localDrawMI, prefix: new HarmonyMethod(pLocal)); any = true; Log("hooked " + _rendererType.Name + "." + _localDrawMI.Name); }
                if (_remoteStrokeMI != null && !IsPatched(_remoteStrokeMI)) { _h.Patch(_remoteStrokeMI, prefix: new HarmonyMethod(pRemote)); any = true; Log("hooked " + _drawerType.Name + "." + _remoteStrokeMI.Name); }

                if (any) _hooked = true;
            }
            catch (Exception e) { Warn("TryHook: " + e.Message); }
        }

        private static bool IsPatched(MethodBase m)
        {
            try
            {
                var pi = HarmonyLib.Harmony.GetPatchInfo(m);
                if (pi == null) return false;
                for (int i = 0; i < pi.Prefixes.Count; i++) if (pi.Prefixes[i].owner == "com.xingmang.graffitiodo") return true;
            }
            catch { }
            return false;
        }

        /// <summary>本机绘制入口：仅在"这一笔的第一个线段绘制前"（isFirstSegmentOfStroke==1，由 Down 置位、首个 DrawLineBlit 后清零）快照 ⇒ 每笔恰好一次、且 RT 尚未被本笔改变。</summary>
        private static void OnLocalDraw(object __instance, object __0)
        {
            try
            {
                if (__instance == null) return;
                if (Deps.ReadByteAt(__instance, OFF_FIRST_SEG) == 0) return;
                object mgr = Deps.Prop(__instance, "_renderTextureManager");
                if (mgr != null) SnapshotFromManager(mgr);
                else SnapshotFromRenderer(__instance);
            }
            catch (Exception e) { Warn("OnLocalDraw: " + e.Message); }
        }

        /// <summary>接收/权威落笔（每笔一次）：落笔前快照。</summary>
        private static void OnRemoteStroke(object __instance)
        {
            try
            {
                if (__instance == null) return;
                object mgr = Deps.Prop(__instance, "_renderTextureManager")
                             ?? WrapAt(__instance, OFF_DRAWER_MANAGER, "RoomItemGraffitiRenderTextureManager");
                if (mgr == null) { Warn("OnRemoteStroke: 拿不到 renderTextureManager，本笔未入栈"); return; }
                SnapshotFromManager(mgr);
            }
            catch (Exception e) { Warn("OnRemoteStroke: " + e.Message); }
        }

        // ================================================================
        //  快照
        // ================================================================

        private static void SnapshotFromRenderer(object renderer)
        {
            try
            {
                RenderTexture rtA = ReadRT(renderer, "rtA", OFF_RT_A);
                RenderTexture rtB = ReadRT(renderer, "rtB", OFF_RT_B);
                RenderTexture maskA = ReadRT(renderer, "maskA", OFF_MASK_A);
                RenderTexture maskB = ReadRT(renderer, "maskB", OFF_MASK_B);
                bool useA = Deps.ReadByteAt(renderer, OFF_USE_A) != 0;
                Push(rtA, rtB, maskA, maskB, useA);
            }
            catch (Exception e) { Warn("SnapshotFromRenderer: " + e.Message); }
        }

        private static void SnapshotFromManager(object mgr)
        {
            try
            {
                RenderTexture rtA = ReadRT(mgr, "RtA", MOFF_RT_A);
                RenderTexture rtB = ReadRT(mgr, "RtB", MOFF_RT_B);
                RenderTexture maskA = ReadRT(mgr, "MaskA", MOFF_MASK_A);
                RenderTexture maskB = ReadRT(mgr, "MaskB", MOFF_MASK_B);
                object u = Deps.Prop(mgr, "UseA");
                bool useA = u != null ? Convert.ToBoolean(u) : Deps.ReadByteAt(mgr, MOFF_USE_A) != 0;
                Push(rtA, rtB, maskA, maskB, useA);
            }
            catch (Exception e) { Warn("SnapshotFromManager: " + e.Message); }
        }

        private static void Push(RenderTexture rtA, RenderTexture rtB, RenderTexture maskA, RenderTexture maskB, bool useA)
        {
            if (rtA == null && rtB == null) return;
            RenderTexture cur = useA ? rtA : rtB;
            if (cur == null) cur = rtA ?? rtB;
            if (cur == null || cur.width <= 0 || cur.height <= 0) return;

            RenderTexture copy = RenderTexture.GetTemporary(cur.width, cur.height, 0, cur.format);
            if (copy == null) return;
            Graphics.CopyTexture(cur, copy);

            _stack.Add(new Snap(copy, rtA, rtB, maskA, maskB));
            while (_stack.Count > MaxSnapshots)
            {
                RenderTexture old = _stack[0].tex;
                _stack.RemoveAt(0);
                try { if (old != null) RenderTexture.ReleaseTemporary(old); } catch { }
            }
        }

        private static RenderTexture ReadRT(object o, string propName, int offset)
        {
            try { var rt = Deps.Prop(o, propName) as RenderTexture; if (rt != null) return rt; } catch { }
            return WrapAt(o, offset, "UnityEngine.RenderTexture") as RenderTexture;
        }

        private static object WrapAt(object o, int offset, string typeName)
        {
            try
            {
                object p = Deps.ReadObjAt(o, offset);
                if (p is IntPtr ip && ip != IntPtr.Zero)
                {
                    Type t = Deps.FindType(typeName.Substring(typeName.LastIndexOf('.') + 1));
                    if (t != null) return Activator.CreateInstance(t, new object[] { ip });
                }
            }
            catch { }
            return null;
        }

        // ================================================================
        //  撤回
        // ================================================================

        /// <summary>Ctrl+Z 入口：房主（或单人/无 lobby）本机权威回退；非房主只发 undoreq 请房主回退（不各自回退，避免分叉）。</summary>
        private static void TriggerUndo()
        {
            try
            {
                if (_stack.Count == 0) { Log("没有可撤回的了"); return; }
                bool owner = !IsInLobby() || IsLobbyOwner();
                Undo(); // 所有情况先本机回退，绝不再等房主
                if (!owner)
                {
                    Log("非房主：已本机撤回（本地优先）");
                    NetBroadcast("undoreq");
                    Log("非房主：sent undoreq");
                }
            }
            catch (Exception e) { Warn("TriggerUndo: " + e.Message); }
        }

        private static void Undo()
        {
            try
            {
                if (_stack.Count == 0) { Log("没有可撤回的了"); return; }
                Snap snap = _stack[_stack.Count - 1];
                _stack.RemoveAt(_stack.Count - 1);

                bool blitA = false, blitB = false;
                if (snap.tex != null)
                {
                    try { if (snap.rtA != null) { Graphics.Blit(snap.tex, snap.rtA); blitA = true; } } catch { }
                    try { if (snap.rtB != null) { Graphics.Blit(snap.tex, snap.rtB); blitB = true; } } catch { }
                }
                ClearStrokeMask(snap.maskA, snap.maskB);
                MarkAsUnsaved();
                try { if (snap.tex != null) RenderTexture.ReleaseTemporary(snap.tex); } catch { }
                Log("撤回：本机 owner=" + IsLobbyOwner() + " 剩=" + _stack.Count
                    + " tex=" + (snap.tex != null) + " rtA=" + blitA + " rtB=" + blitB);

                Stage2OnUndo();
            }
            catch (Exception e) { Warn("Undo: " + e.Message); }
        }

        private static void ClearStrokeMask(RenderTexture maskA, RenderTexture maskB)
        {
            try
            {
                if (_clearStrokeMaskMI == null)
                {
                    Type t = Deps.FindType("GraffitiDrawingUtility");
                    if (t != null)
                        foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                            if (m.Name == "ClearStrokeMask" && m.GetParameters().Length == 2) { _clearStrokeMaskMI = m; break; }
                }
                if (_clearStrokeMaskMI == null || (maskA == null && maskB == null)) return;
                _clearStrokeMaskMI.Invoke(null, new object[] { maskA, maskB });
            }
            catch (Exception e) { Warn("ClearStrokeMask: " + e.Message); }
        }

        private static void MarkAsUnsaved()
        {
            try
            {
                if (_markUnsavedMI == null)
                {
                    Type st = Deps.FindType("RoomItemGraffitiStorageManager");
                    if (st != null)
                        foreach (MethodInfo m in st.GetMethods(Deps.BF))
                            if (m.Name == "MarkAsUnsaved" && m.GetParameters().Length == 0) { _markUnsavedMI = m; break; }
                }
                if (_markUnsavedMI == null) return;
                object storage = FindStorageManager();
                if (storage == null) return;
                _markUnsavedMI.Invoke(storage, null);
            }
            catch (Exception e) { Warn("MarkAsUnsaved: " + e.Message); }
        }

        private static object FindStorageManager()
        {
            try
            {
                Type at = FindApplierType();
                if (at == null) return null;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(at));
                if (arr == null) return null;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    object applier = Deps.Retype(at, o);
                    object storage = Deps.Prop(applier, "_storageManager") ?? WrapAt(applier, OFF_APPLIER_STORAGE, "RoomItemGraffitiStorageManager");
                    if (storage != null) return storage;
                }
            }
            catch (Exception e) { Warn("FindStorageManager: " + e.Message); }
            return null;
        }

        private static Type FindApplierType()
        {
            Type t = Deps.FindType("RoomItemObjectGraffityApplier");
            if (t != null) return t;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch { continue; }
                if (types == null) continue;
                foreach (var x in types) if (x != null && x.Name.Contains("GraffityApplier")) return x;
            }
            return null;
        }

        private static void ClearStack()
        {
            try
            {
                for (int i = 0; i < _stack.Count; i++)
                    try { if (_stack[i].tex != null) RenderTexture.ReleaseTemporary(_stack[i].tex); } catch { }
            }
            catch { }
            _stack.Clear();
        }

        private static void Log(string s) { MelonLogger.Msg(Tag + s); }
        private static void Warn(string s) { MelonLogger.Warning(Tag + s); }
    }
}
