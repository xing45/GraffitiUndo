using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using MelonLoader;
using UnityEngine;

namespace GraffitiUndo
{
    /// <summary>
    /// GraffitiUndo 的联机一致（Stage 2）分文件。
    ///
    /// mod↔mod 通道（照抄 CoDecor 已验证的做法）：
    ///   · 发送：`SteamNetworkSessionManager.SendMessageToAll(MessageEnvelope)`，
    ///           MessageEnvelope 用 `NetworkMessageType.TimerFocusFinish(17)` 当静默载波，payload 以 "GRUNDO1|" 开头。
    ///   · 接收：Harmony 前缀钩 `MessageEnvelopeRouter` 的 `Send(BaseId, MessageEnvelope)`，payload 前缀匹配即归我们处理。
    ///
    /// 撤回联机一致：
    ///   · 房主端 Ctrl+Z → 本机回退（基类已做）+ 广播 "resync"。
    ///   · 客端收到 "resync" → 调本机 `GraffitiSyncClientFlow.RequestSync()` 走游戏原生整图同步
    ///                     （房主用回退后的 RT 生成整图）→ 客端覆盖式 ApplyTile ⇒ 抹除传播。
    ///       注：不需要截断 host 的 `_allStrokes`——客户端是在"撤回之后"才发 SyncRequest，房主据此设
    ///           t0 = 当前 seq，PostSnapshotDiffLog 的 diff = seq>t0（空的），本来就不会把旧笔补回来。
    ///   · 非房主端 Ctrl+Z → **只**广播 "undoreq"（不自行回退），由房主端执行权威回退。
    ///
    /// 房主判定：每次操作实时 `INetworkSessionManager.GetCurrentLobbyOwnerId() == GetMyId()`（不绑定固定房主）。
    /// </summary>
    public partial class GraffitiUndoMod
    {
        private const string NET_TAG = "GRUNDO1|";
        private const int NET_CARRIER = 17;   // NetworkMessageType.TimerFocusFinish（路由器静默 no-op）
        private const int OFF_COORD_CLIENTFLOW = 0xB0;

        private static HarmonyLib.Harmony _netHarmony;
        private static bool _netReady, _netPatched, _inboundPatched, _inboundWarned;
        private static float _nextNetResolve;
        private static Type _tNet, _tRouter, _tEnvelope, _tMsgType, _tBaseId, _tCoord;
        private static PropertyInfo _pEnvPayload, _pFromId;
        private static FieldInfo _fEnvPayload, _fFromId;
        private static object _net;

        private static void NetUpdate()
        {
            try
            {
                if (!_netReady && Time.unscaledTime >= _nextNetResolve)
                {
                    _nextNetResolve = Time.unscaledTime + 1f;
                    NetEnsureReady();
                }
            }
            catch { }
        }

        private static void NetEnsureReady()
        {
            if (_netReady) return;
            if (_tNet == null) _tNet = Deps.FindType("SteamNetworkSessionManager");
            if (_tRouter == null) _tRouter = Deps.FindType("MessageEnvelopeRouter");
            if (_tEnvelope == null) _tEnvelope = Deps.FindType("MessageEnvelope");
            if (_tMsgType == null) _tMsgType = Deps.FindType("NetworkMessageType");
            if (_tBaseId == null) _tBaseId = Deps.FindType("BaseId");
            if (_tCoord == null) _tCoord = Deps.FindType("GraffitiSyncCoordinator");

            try
            {
                if (_tEnvelope != null && _pEnvPayload == null)
                {
                    _pEnvPayload = _tEnvelope.GetProperty("Payload", Deps.BF);
                    _fEnvPayload = _tEnvelope.GetField("<Payload>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
                }
                if (_tBaseId != null && _pFromId == null)
                {
                    _pFromId = _tBaseId.GetProperty("Id", Deps.BF);
                    _fFromId = _tBaseId.GetField("<Id>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
                }
            }
            catch { }

            bool ok = _tNet != null && _tEnvelope != null && _tMsgType != null;
            if (ok && !_netPatched && _tRouter != null) _netPatched = NetTryPatchRouter();
            if (ok && !_inboundPatched) _inboundPatched = NetTryPatchInbound();
            if (ok && _inboundPatched)
            {
                _netReady = true;
                Log("net channel ready (" + NET_TAG + ")");
            }
        }

        private static bool NetTryPatchRouter()
        {
            try
            {
                MethodInfo target = null;
                foreach (MethodInfo m in _tRouter.GetMethods(Deps.BF))
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 2) continue;
                    if (ps[0].ParameterType.Name != "BaseId") continue;
                    if (ps[1].ParameterType.Name != "MessageEnvelope") continue;
                    target = m; break;
                }
                if (target == null) return false;
                if (_netHarmony == null) _netHarmony = new HarmonyLib.Harmony("com.xingmang.graffitiodo.net");
                _netHarmony.Patch(target, prefix: new HarmonyMethod(
                    typeof(GraffitiUndoMod).GetMethod(nameof(NetRouterPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                Log("patched router Send (" + target.Name + ")");
                return true;
            }
            catch (Exception e) { Warn("patch router: " + e.Message); return false; }
        }

        private static bool NetTryPatchInbound()
        {
            try
            {
                if (_tNet == null) return false;
                MethodInfo target = null;
                foreach (MethodInfo m in _tNet.GetMethods(Deps.BF))
                {
                    if (m.Name != "OnMessageReceivedEvent") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 2 && ps[1].ParameterType == typeof(string)) { target = m; break; }
                }
                if (target == null)
                {
                    if (!_inboundWarned)
                    {
                        _inboundWarned = true;
                        Warn("inbound target not found: SteamNetworkSessionManager.OnMessageReceivedEvent(CSteamID,string)");
                    }
                    return false;
                }
                if (_netHarmony == null) _netHarmony = new HarmonyLib.Harmony("com.xingmang.graffitiodo.net");
                MethodInfo prefix = typeof(GraffitiUndoMod).GetMethod(nameof(NetInboundPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                if (prefix == null) return false;
                _netHarmony.Patch(target, prefix: new HarmonyMethod(prefix));
                Log("patched inbound OnMessageReceivedEvent (P2P)");
                return true;
            }
            catch (Exception e) { Warn("patch inbound: " + e.Message); return false; }
        }

        private static void NetInboundPrefix(string __1)
        {
            try
            {
                string msg = __1;
                if (string.IsNullOrEmpty(msg)) return;
                int i = msg.IndexOf(NET_TAG, StringComparison.Ordinal);
                if (i < 0) return;
                int s = i + NET_TAG.Length;
                int e = msg.IndexOf('"', s);
                string body = e > s ? msg.Substring(s, e - s) : msg.Substring(s);
                string from = JsonField(msg, "From") ?? JsonField(msg, "from") ?? "?";
                if (from == GetMyIdString()) return;
                NetOnBody(from, body);
            }
            catch (Exception e) { Warn("OnInbound: " + e.Message); }
        }

        private static string JsonField(string json, string key)
        {
            try
            {
                string needle = "\"" + key + "\"";
                int i = json.IndexOf(needle, StringComparison.Ordinal);
                if (i < 0) return null;
                int c = json.IndexOf(':', i + needle.Length);
                if (c < 0) return null;
                int q1 = json.IndexOf('"', c + 1);
                if (q1 < 0) return null;
                int q2 = json.IndexOf('"', q1 + 1);
                if (q2 <= q1) return null;
                return json.Substring(q1 + 1, q2 - q1 - 1);
            }
            catch { return null; }
        }

        private static void NetRouterPrefix(object __0, object __1)
        {
            try
            {
                if (__1 == null) return;
                string payload = GetEnvPayload(__1);
                if (string.IsNullOrEmpty(payload) || !payload.StartsWith(NET_TAG)) return;
                NetOnBody(GetFromId(__0), payload.Substring(NET_TAG.Length));
            }
            catch { }
        }

        private static void NetOnBody(string sender, string body)
        {
            try
            {
                if (body == "resync")
                {
                    if (IsLobbyOwner()) return;      // 房主自己不需要
                    Log("<< resync from " + sender + " → 重新拉整图");
                    TryRequestSync();
                }
                else if (body == "undoreq")
                {
                    if (!IsLobbyOwner()) return;      // 只有房主端执行权威回退
                    Log("<< undoreq from " + sender + " → 房主执行回退");
                    Undo();
                }
            }
            catch (Exception e) { Warn("NetOnBody: " + e.Message); }
        }

        // ================================================================
        //  Undo 之后（由基类 Undo() 调）
        // ================================================================

        private static void Stage2OnUndo()
        {
            try
            {
                if (!IsLobbyOwner()) return;      // 单人/lobby null/非房主：不广播
                NetBroadcast("resync");
                Log("房主撤回：已广播 resync（客端走原生整图同步抹除）");
            }
            catch (Exception e) { Warn("Stage2OnUndo: " + e.Message); }
        }

        // ================================================================
        //  游戏对象取用
        // ================================================================

        private static object GetNetwork()
        {
            if (_net != null) return _net;
            if (_tNet == null) return null;
            try
            {
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(_tNet));
                if (arr != null)
                    for (int i = 0; i < arr.Length; i++)
                    {
                        UnityEngine.Object o;
                        try { o = arr[i]; } catch { continue; }
                        if (o == null) continue;
                        _net = Deps.Retype(_tNet, o);
                        break;
                    }
            }
            catch { }
            return _net;
        }

        private static bool IsLobbyOwner()
        {
            try
            {
                object net = GetNetwork();
                if (net == null) return false;
                string owner = Deps.Call(net, "GetCurrentLobbyOwnerId") as string;
                string me = Deps.Call(net, "GetMyId") as string;
                return !string.IsNullOrEmpty(owner) && owner == me;
            }
            catch { return false; }
        }

        private static bool IsInLobby()
        {
            try { return GetNetwork() != null; } catch { return false; }
        }

        private static object FindCoordinator()
        {
            try
            {
                if (_tCoord == null) _tCoord = Deps.FindType("GraffitiSyncCoordinator");
                if (_tCoord == null) return null;
                var arr = Resources.FindObjectsOfTypeAll(Il2CppType.From(_tCoord));
                if (arr == null) return null;
                for (int i = 0; i < arr.Length; i++)
                {
                    UnityEngine.Object o;
                    try { o = arr[i]; } catch { continue; }
                    if (o == null) continue;
                    return Deps.Retype(_tCoord, o);
                }
            }
            catch { }
            return null;
        }

        private static void TryRequestSync()
        {
            try
            {
                object coord = FindCoordinator();
                if (coord == null) { Warn("RequestSync: 找不到 GraffitiSyncCoordinator"); return; }
                object clientFlow = Deps.Prop(coord, "_clientFlow") ?? WrapAt(coord, OFF_COORD_CLIENTFLOW, "GraffitiSyncClientFlow");
                if (clientFlow == null) { Warn("RequestSync: 找不到 clientFlow"); return; }
                Deps.Call(clientFlow, "RequestSync", "gr-undo");
            }
            catch (Exception e) { Warn("RequestSync: " + e.Message); }
        }

        // ================================================================
        //  发送
        // ================================================================

        private static void NetBroadcast(string body)
        {
            try
            {
                object net = GetNetwork();
                if (net == null) return;                  // 不在联机房：静默
                if (_tEnvelope == null || _tMsgType == null) return;
                object env = MakeEnvelope(NET_TAG + body);
                foreach (MethodInfo m in FindSendMethods("SendMessageToAll"))
                {
                    try { m.Invoke(net, new object[] { env }); return; }
                    catch { }
                }
            }
            catch (Exception e) { Warn("NetBroadcast: " + e.Message); }
        }

        private static List<MethodInfo> FindSendMethods(string name)
        {
            var list = new List<MethodInfo>();
            try { foreach (Type iface in _tNet.GetInterfaces()) { try { MethodInfo mi = iface.GetMethod(name, new[] { _tEnvelope }); if (mi != null) list.Add(mi); } catch { } } } catch { }
            try { MethodInfo m = _tNet.GetMethod(name, new[] { _tEnvelope }); if (m != null) list.Add(m); } catch { }
            try
            {
                foreach (MethodInfo m in _tNet.GetMethods(Deps.BF))
                {
                    if (!m.Name.EndsWith(name, StringComparison.Ordinal)) continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == _tEnvelope) list.Add(m);
                }
            }
            catch { }
            return list;
        }

        private static object MakeEnvelope(string payload)
        {
            object typeVal = Enum.ToObject(_tMsgType, NET_CARRIER);
            long ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return Activator.CreateInstance(_tEnvelope, new object[] { GetMyIdString(), ts, typeVal, payload });
        }

        private static string GetMyIdString()
        {
            try { object net = GetNetwork(); return net != null ? (Deps.Call(net, "GetMyId") as string) ?? "?" : "?"; }
            catch { return "?"; }
        }

        private static string GetEnvPayload(object env)
        {
            try { if (_pEnvPayload != null) return _pEnvPayload.GetValue(env) as string; } catch { }
            try { if (_fEnvPayload != null) return _fEnvPayload.GetValue(env) as string; } catch { }
            return null;
        }

        private static string GetFromId(object from)
        {
            if (from == null) return "?";
            try { if (_pFromId != null) { var v = _pFromId.GetValue(from) as string; if (!string.IsNullOrEmpty(v)) return v; } } catch { }
            try { if (_fFromId != null) { var v = _fFromId.GetValue(from) as string; if (!string.IsNullOrEmpty(v)) return v; } } catch { }
            try { return from.ToString(); } catch { return "?"; }
        }
    }
}
