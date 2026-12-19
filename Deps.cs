using System;
using System.Collections.Generic;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes;
using MelonLoader;

namespace GraffitiUndo
{
    /// <summary>反射小工具（照抄项目里其它 mod）：读 il2cpp 字段/属性、重包真实类型、按偏移直读内存。</summary>
    internal static class Deps
    {
        internal const BindingFlags BF = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        internal static object Prop(object o, string name)
        {
            if (o == null) return null;
            try
            {
                Type t = o.GetType();
                PropertyInfo p = t.GetProperty(name, BF);
                if (p == null || !p.CanRead) return null;
                return p.GetValue(o);
            }
            catch (Exception e) { MelonLogger.Warning("[GraffitiUndo] Prop(" + name + "): " + e.Message); return null; }
        }

        internal static object Call(object o, string name, params object[] args)
        {
            if (o == null) return null;
            try
            {
                int n = args == null ? 0 : args.Length;
                Type t = o.GetType();
                var types = new List<Type>();
                for (Type c = t; c != null; c = c.BaseType) types.Add(c);
                types.AddRange(t.GetInterfaces());
                foreach (Type tt in types)
                {
                    MethodInfo[] ms;
                    try { ms = tt.GetMethods(BF); } catch { continue; }
                    foreach (MethodInfo m in ms)
                    {
                        if (m.Name != name) continue;
                        if (m.GetParameters().Length != n) continue;
                        return m.Invoke(o, args);
                    }
                }
                MelonLogger.Warning("[GraffitiUndo] Call(" + name + "/" + n + ") not found on " + t.Name);
            }
            catch (Exception e)
            {
                Exception inner = e.InnerException ?? e;
                MelonLogger.Warning("[GraffitiUndo] Call(" + name + "): " + inner.GetType().Name + " " + inner.Message);
            }
            return null;
        }

        internal static object Retype(Type concrete, UnityEngine.Object o)
        {
            if (concrete == null || o == null) return null;
            try
            {
                var ptr = ((Il2CppObjectBase)o).Pointer;
                return Activator.CreateInstance(concrete, new object[] { ptr });
            }
            catch (Exception e) { MelonLogger.Warning("[GraffitiUndo] Retype(" + concrete.Name + "): " + e.Message); return null; }
        }

        internal static Type FindType(string shortName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch { continue; }
                if (types == null) continue;
                foreach (var t in types)
                {
                    if (t != null && t.Name == shortName) return t;
                }
            }
            return null;
        }

        // —— 按 dump 偏移直读 il2cpp 对象内存（私有字段拿不到 FieldInfo 时用） ——

        internal static unsafe IntPtr Ptr(object o)
        {
            if (o == null) return IntPtr.Zero;
            return ((Il2CppObjectBase)o).Pointer;
        }

        internal static unsafe object ReadObjAt(object o, int off)
        {
            if (o == null) return null;
            IntPtr p = Ptr(o);
            if (p == IntPtr.Zero) return null;
            IntPtr v = *(IntPtr*)((byte*)p + off);
            if (v == IntPtr.Zero) return null;
            return v;
        }

        internal static unsafe int ReadIntAt(object o, int off)
        {
            if (o == null) return 0;
            IntPtr p = Ptr(o);
            if (p == IntPtr.Zero) return 0;
            return *(int*)((byte*)p + off);
        }

        internal static unsafe byte ReadByteAt(object o, int off)
        {
            if (o == null) return 0;
            IntPtr p = Ptr(o);
            if (p == IntPtr.Zero) return 0;
            return *((byte*)p + off);
        }
    }
}
