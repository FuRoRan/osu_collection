using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using HarmonyLib;

public static class OsuCollHook
{
    const string LeaveSaveMethod = "#=zNqQFb4iQ_M4CK2zm5aFZeSM=";
    static string filterPath = "game_filter.txt";
    static string logPath = "hook_log.txt";

    static readonly object StateLock = new object();
    static readonly object LogLock = new object();

    static bool filterEnabled;
    static HashSet<string> filterSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static string collectionName = "";
    static volatile bool pending = true;
    static object appliedInstance;
    static long lastStamp = -1;
    static long lastLen = -1;
    static bool patched;

    static Type ssType;
    static Type beatmapType;
    static MethodInfo matcherMethod;
    static MethodInfo getterMethod;
    static MethodInfo refreshMethod;
    static FieldInfo md5Field;
    static FieldInfo treeMgrField;
    static FieldInfo tbField;
    static object ssInstance;
    static string dataDir = "";
    static string selectedPath = "selected.txt";
    static string statePath = "game_state.txt";
    static MethodInfo selectMethod;
    static MethodInfo select2Method;
    static string lastSelectedMd5 = "";
    static MemberInfo loadingMember;
    static FieldInfo modeField;
    static readonly List<string> leaveSaveNames = new List<string>();
    static bool lastStatePlaying;
    static string lastModeName = "";
    static long selectEnterTick;
    static long lastSelectApplyTicks;
    static bool stateWrittenOnce;
    static long lastStateWriteTicks;

    static int lastLogMinute = -1;
    static int inited;
    static FieldInfo treeItemsField, treeHideField, treeBmField;
    static MethodInfo treeApplyMethod, treeScrollMethod, treeCountMethod;
    static Type treeItemType;
    static bool treeFilterApplied;

    static void Log(string s)
    {
        lock (LogLock)
        {
            try { File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\n"); } catch { }
        }
    }

    static void LogOnce(string s)
    {
        int m = DateTime.Now.Minute;
        if (m != lastLogMinute) { lastLogMinute = m; Log(s); }
    }

    static void ScheduleLiveRefresh(bool quiet = false)
    {
        try
        {
            object ss;
            lock (StateLock) ss = ssInstance;
            if (ss == null || refreshMethod == null) return;
            Form form = null;
            try
            {
                foreach (Form f in Application.OpenForms)
                {
                    if (f == null || !f.IsHandleCreated) continue;
                    form = f;
                    if (string.Equals(f.Text, "osu!", StringComparison.Ordinal)) break;
                }
            }
            catch { }
            if (form == null) { LogOnce("no winforms form for live refresh"); return; }
            Action act = delegate
            {
                try
                {
                    lock (StateLock) { pending = false; appliedInstance = filterEnabled ? ss : null; }
                    refreshMethod.Invoke(ss, new object[] { true });
                    if (!quiet) Log("live refresh enabled=" + filterEnabled + " md5=" + filterSet.Count);
                }
                catch (Exception e) { LogOnce("live refresh error " + e.Message); }
            };
            try { form.BeginInvoke(act); }
            catch (Exception e) { LogOnce("live refresh schedule error " + e.Message); }
        }
        catch (Exception e) { LogOnce("schedule error " + e.Message); }
    }

    static void SetPaths(string filter)
    {
        string dir = Path.GetDirectoryName(filter);
        if (!string.IsNullOrEmpty(dir)) { logPath = Path.Combine(dir, "hook_log.txt"); dataDir = dir; selectedPath = Path.Combine(dir, "selected.txt"); statePath = Path.Combine(dir, "game_state.txt"); }
        filterPath = filter;
    }

    public static int Initialize(string arg)
    {
        if (System.Threading.Interlocked.Exchange(ref inited, 1) == 1)
        {
            // 主程序换了文件夹（或重启）后再次注入：不重复打补丁，只改用新的数据目录
            if (!string.IsNullOrEmpty(arg) && !string.Equals(arg, filterPath, StringComparison.OrdinalIgnoreCase))
            {
                SetPaths(arg);
                Log("== already initialized, switched to " + arg);
                lastStamp = lastLen = -1;
            }
            else Log("already initialized, skip");
            return 0;
        }
        try
        {
            if (!string.IsNullOrEmpty(arg))
            {
                SetPaths(arg);
            }
            Log("== osu_coll_hook init pid=" + Process.GetCurrentProcess().Id + " filter=" + filterPath + " arg=" + arg);
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            LoadFilter(true);
            try { if (File.Exists(filterPath)) { var fi = new FileInfo(filterPath); lastStamp = fi.LastWriteTimeUtc.Ticks; lastLen = fi.Length; } } catch { }
            new Thread(Work) { IsBackground = true }.Start();
            new Thread(Monitor) { IsBackground = true }.Start();
        }
        catch (Exception e) { Log("init fail " + e); }
        return 0;
    }

    static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        try
        {
            string name = new AssemblyName(args.Name).Name;
            string ownDir = Path.GetDirectoryName(typeof(OsuCollHook).Assembly.Location ?? "");
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (var dir in new[] { ownDir, baseDir })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                string p = Path.Combine(dir, name + ".dll");
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
        }
        catch { }
        return null;
    }

    // ---------- filter file ----------
    static void LoadFilter(bool initial)
    {
        try
        {
            bool en = false;
            string coll = "";
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(filterPath))
            {
                string text;
                using (var fs = new FileStream(filterPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    text = sr.ReadToEnd();
                }
                string[] allLines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                bool complete = false;
                for (int i = allLines.Length - 1; i >= 0; i--)
                {
                    string t = allLines[i].Trim();
                    if (t.Length == 0) continue;
                    complete = t == "#end";
                    break;
                }
                if (!complete) return; // 文件正在写入（或不是本版本格式）：保持上一次筛选，写完后再载入
                foreach (var raw in allLines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "enabled") en = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                    else if (k == "collection") coll = v;
                    else if (k == "md5")
                    {
                        foreach (var t in v.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string x = t.Trim().ToLowerInvariant();
                            if (x.Length == 32) set.Add(x);
                        }
                    }
                }
            }
            bool changed = false;
            lock (StateLock)
            {
                changed = initial || en != filterEnabled || set.Count != filterSet.Count || !set.SetEquals(filterSet) || coll != collectionName;
                filterEnabled = en;
                filterSet = set;
                collectionName = coll;
                if (changed)
                {
                    pending = true;
                    appliedInstance = null;
                    Log("filter loaded enabled=" + en + " md5=" + set.Count + " collection=" + coll + " (changed)");
                }
            }
            if (changed && patched) ScheduleLiveRefresh();
        }
        catch (Exception e) { Log("LoadFilter error " + e.Message); }
    }

    static void Monitor()
    {
        while (true)
        {
            try
            {
                bool exists = File.Exists(filterPath);
                if (exists)
                {
                    var fi = new FileInfo(filterPath);
                    long st = fi.LastWriteTimeUtc.Ticks, ln = fi.Length;
                    if (st != lastStamp || ln != lastLen) { lastStamp = st; lastLen = ln; LoadFilter(false); }
                }
                else if (lastStamp != 0 || lastLen != 0)
                {
                    lastStamp = 0; lastLen = 0;
                    lock (StateLock)
                    {
                        if (filterEnabled || filterSet.Count > 0)
                        {
                            filterEnabled = false;
                            filterSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            collectionName = "";
                            pending = true;
                            appliedInstance = null;
                            Log("filter file gone -> disabled");
                        }
                    }
                }
            }
            catch (Exception e) { LogOnce("Monitor error " + e.Message); }
            try { PollGameState(); } catch { }
            Thread.Sleep(400);
        }
    }

    static void PollGameState()
    {
        try
        {
            bool playing = false;
            string modeName = "";
            if (modeField != null)
            {
                object v = modeField.GetValue(null);
                if (v != null) { modeName = v.ToString(); if (string.Equals(modeName, "Play", StringComparison.Ordinal)) playing = true; }
            }
            long now = DateTime.UtcNow.Ticks;
            if (modeName != lastModeName)
            {
                lastModeName = modeName;
                selectEnterTick = now;
                LogOnce("mode -> " + (modeName.Length == 0 ? "(none)" : modeName));
            }
            if (filterEnabled && patched && modeName == "SelectPlay" && ssInstance != null && !pending)
            {
                long sinceEnter = now - selectEnterTick;
                if (sinceEnter >= 0 && sinceEnter < 4 * TimeSpan.TicksPerSecond && now - lastSelectApplyTicks > 350 * TimeSpan.TicksPerMillisecond)
                {
                    string cur = "";
                    try { if (getterMethod != null) cur = (getterMethod.Invoke(ssInstance, null) as string) ?? ""; } catch { cur = ""; }
                    if (cur.Length == 0)
                    {
                        lastSelectApplyTicks = now;
                        ScheduleLiveRefresh(true);
                    }
                }
            }
            bool changed = !stateWrittenOnce || playing != lastStatePlaying;
            if (changed || now - lastStateWriteTicks >= TimeSpan.TicksPerSecond)
            {
                stateWrittenOnce = true;
                lastStatePlaying = playing;
                lastStateWriteTicks = now;
                string text = "playing=" + (playing ? "1" : "0") + "\npid=" + Process.GetCurrentProcess().Id + "\nhb=" + now + "\n#end\n";
                File.WriteAllText(statePath, text, new UTF8Encoding(false));
            }
        }
        catch (Exception e) { LogOnce("state write error " + e.Message); }
    }

    // ---------- IL helpers ----------
    class Ins { public OpCode Op; public int Token; }
    static readonly OpCode[] OneByte = new OpCode[256];
    static readonly OpCode[] TwoByte = new OpCode[256];

    static void InitOpCodes()
    {
        if (OneByte[0x20].Size != 0) return;
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (f.FieldType != typeof(OpCode)) continue;
            var op = (OpCode)f.GetValue(null);
            ushort v = (ushort)op.Value;
            if (v < 0x100) OneByte[v] = op; else TwoByte[v & 0xff] = op;
        }
    }

    static List<Ins> ReadIns(MethodBase m)
    {
        var list = new List<Ins>();
        MethodBody body;
        try { body = m.GetMethodBody(); } catch { return list; }
        if (body == null) return list;
        byte[] il = body.GetILAsByteArray();
        if (il == null) return list;
        int i = 0;
        while (i < il.Length)
        {
            OpCode op;
            byte b = il[i++];
            if (b == 0xfe) { if (i >= il.Length) break; op = TwoByte[il[i++]]; if (op.Size == 0) break; }
            else { op = OneByte[b]; if (op.Size == 0) break; }
            int tok = 0, size = 0;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: size = 0; break;
                case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: size = 1; break;
                case OperandType.InlineVar: size = 2; break;
                case OperandType.InlineBrTarget: case OperandType.InlineField: case OperandType.InlineMethod:
                case OperandType.InlineSig: case OperandType.InlineString: case OperandType.InlineTok:
                case OperandType.InlineType: case OperandType.InlineI: case OperandType.ShortInlineR: size = 4; break;
                case OperandType.InlineSwitch: if (i + 4 > il.Length) return list; int n = BitConverter.ToInt32(il, i); size = 4 + 4 * n; break;
                case OperandType.InlineI8: case OperandType.InlineR: size = 8; break;
                default: size = 0; break;
            }
            if ((op.OperandType == OperandType.InlineString || op.OperandType == OperandType.InlineField || op.OperandType == OperandType.InlineMethod) && i + 4 <= il.Length) tok = BitConverter.ToInt32(il, i);
            i += size;
            list.Add(new Ins { Op = op, Token = tok });
        }
        return list;
    }

    // 方法里访问静态字段、调用方法的指令和元数据标记（CursorTracker 统计引用次数用）
    static List<KeyValuePair<OpCode, int>> FieldAndCallTokens(MethodBase m)
    {
        var list = new List<KeyValuePair<OpCode, int>>();
        foreach (var i in ReadIns(m))
            if (i.Op == OpCodes.Ldsfld || i.Op == OpCodes.Ldsflda || i.Op == OpCodes.Call || i.Op == OpCodes.Callvirt)
                list.Add(new KeyValuePair<OpCode, int>(i.Op, i.Token));
        return list;
    }

    static bool MatchSig(List<Ins> ins, OpCode[] sig)
    {
        int k = 0;
        for (int i = 0; i < ins.Count; i++)
        {
            if (ins[i].Op == sig[k]) { k++; if (k == sig.Length) return true; }
            else k = 0;
        }
        return false;
    }

    static string TN(Type t)
    {
        if (t == null) return "<null>";
        if (t.IsByRef) return TN(t.GetElementType()) + "&";
        if (t.IsArray) return TN(t.GetElementType()) + "[]";
        if (t.IsGenericType)
        {
            string n = t.Name; int idx = n.IndexOf('`'); if (idx > 0) n = n.Substring(0, idx);
            return n + "<" + string.Join(",", t.GetGenericArguments().Select(TN).ToArray()) + ">";
        }
        return t.Name;
    }

    static Type FindSongSelection()
    {
        OpCode[] sigChoose = new[] { OpCodes.Ldfld, OpCodes.Ldfld, OpCodes.Ldloc_0, OpCodes.Callvirt, OpCodes.Ldarg_0, OpCodes.Ldfld, OpCodes.Ldloc_0, OpCodes.Box, OpCodes.Ldc_I4_1, OpCodes.Callvirt };
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (a.IsDynamic || a.GetName().Name != "osu!") continue;
            Type[] ts;
            try { ts = a.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(x => x != null).ToArray(); }
            foreach (var t in ts)
            {
                if (t == null) continue;
                MethodInfo[] ms;
                try { ms = t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); } catch { continue; }
                bool hasMatcher = false;
                foreach (var m in ms)
                {
                    if (!m.IsStatic || m.ReturnType != typeof(bool)) continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 2 && ps[1].ParameterType == typeof(string) && ps[0].ParameterType != typeof(string) && !ps[0].ParameterType.IsPrimitive && !ps[0].ParameterType.IsArray)
                    { hasMatcher = true; break; }
                }
                if (hasMatcher)
                {
                    FieldInfo tf; MethodInfo tg;
                    if (FindRefreshByStructure(t, out tf, out tg) != null) return t;
                }
                foreach (var m in ms)
                {
                    var ins = ReadIns(m);
                    if (ins.Count < 5) continue;
                    if (MatchSig(ins, sigChoose)) return t;
                }
            }
        }
        return null;
    }

    // ---------- structural auto-detection (version tolerant) ----------
    static FieldInfo RF(MethodBase m, int tok)
    {
        try
        {
            Type[] targs = (m.DeclaringType != null && m.DeclaringType.IsGenericType) ? m.DeclaringType.GetGenericArguments() : null;
            Type[] margs = (m is MethodInfo && m.IsGenericMethod) ? ((MethodInfo)m).GetGenericArguments() : null;
            return m.Module.ResolveField(tok, targs, margs);
        }
        catch { return null; }
    }

    static MethodBase RM(MethodBase m, int tok)
    {
        try
        {
            Type[] targs = (m.DeclaringType != null && m.DeclaringType.IsGenericType) ? m.DeclaringType.GetGenericArguments() : null;
            Type[] margs = (m is MethodInfo && m.IsGenericMethod) ? ((MethodInfo)m).GetGenericArguments() : null;
            return m.Module.ResolveMethod(tok, targs, margs);
        }
        catch { return null; }
    }

    static bool SameMethod(MethodBase a, MethodBase b)
    {
        if (a == null || b == null) return false;
        try
        {
            if (a == b) return true;
            var ai = a as MethodInfo; var bi = b as MethodInfo;
            if (ai == null || bi == null) return false;
            if (ai.Name != bi.Name) return false;
            Type da = ai.DeclaringType, db = bi.DeclaringType;
            if (da == null || db == null) return false;
            if (da != db && !da.IsAssignableFrom(db) && !db.IsAssignableFrom(da)) return false;
            var pa = ai.GetParameters(); var pb = bi.GetParameters();
            if (pa.Length != pb.Length) return false;
            for (int i = 0; i < pa.Length; i++) if (pa[i].ParameterType != pb[i].ParameterType) return false;
            return true;
        }
        catch { return false; }
    }

    static bool CallsAny(MethodBase caller, MethodBase callee)
    {
        foreach (var x in ReadIns(caller))
        {
            if (x.Op != OpCodes.Call && x.Op != OpCodes.Callvirt) continue;
            var cm = RM(caller, x.Token);
            if (SameMethod(cm, callee)) return true;
        }
        return false;
    }

    // Find SongSelection 的 (bool)->void 刷新方法（判断依据：它调用静态的 (string)->字符串序列 查询拆分方法），
    // 并从其 IL 中识别搜索文本框字段与文本 getter。识别不了时返回 null。
    static MethodInfo FindRefreshByStructure(Type ss, out FieldInfo tbFld, out MethodInfo getter)
    {
        tbFld = null; getter = null;
        var splitters = new List<MethodInfo>();
        foreach (var m in ss.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (m.ReturnType == typeof(string) || !typeof(System.Collections.IEnumerable).IsAssignableFrom(m.ReturnType)) continue;
            var ps = m.GetParameters();
            if (ps.Length == 1 && ps[0].ParameterType == typeof(string)) splitters.Add(m);
        }
        if (splitters.Count == 0) return null;
        MethodInfo best = null; int bestHits = 0;
        foreach (var m in ss.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (m.ReturnType != typeof(void)) continue;
            var ps = m.GetParameters();
            if (ps.Length != 1 || ps[0].ParameterType != typeof(bool)) continue;
            var ins = ReadIns(m);
            bool callsSplitter = false;
            for (int i = 0; i < ins.Count && !callsSplitter; i++)
            {
                if (ins[i].Op != OpCodes.Call && ins[i].Op != OpCodes.Callvirt) continue;
                var cm = RM(m, ins[i].Token) as MethodInfo;
                if (cm == null) continue;
                for (int k = 0; k < splitters.Count; k++) if (SameMethod(cm, splitters[k])) { callsSplitter = true; break; }
            }
            if (!callsSplitter) continue;
            FieldInfo tf = null; MethodInfo tg = null; int hits = 0;
            for (int i = 0; i < ins.Count; i++)
            {
                if (ins[i].Op != OpCodes.Ldfld && ins[i].Op != OpCodes.Ldflda) continue;
                var f = RF(m, ins[i].Token);
                if (f == null || f.DeclaringType == null) continue;
                if (f.DeclaringType != ss && !f.DeclaringType.IsAssignableFrom(ss)) continue;
                for (int j = i + 1; j < Math.Min(i + 4, ins.Count); j++)
                {
                    if (ins[j].Op != OpCodes.Call && ins[j].Op != OpCodes.Callvirt) continue;
                    var gm = RM(m, ins[j].Token) as MethodInfo;
                    if (gm == null || gm.IsStatic || gm.GetParameters().Length != 0 || gm.ReturnType != typeof(string)) continue;
                    if (gm.DeclaringType == null || !gm.DeclaringType.IsAssignableFrom(f.FieldType)) continue;
                    if (tf == null) { tf = f; tg = gm; }
                    hits++;
                    break;
                }
            }
            if (tf != null && hits > bestHits) { best = m; bestHits = hits; tbFld = tf; getter = tg; }
        }
        return best;
    }

    // 找到调用文本 getter 的 0 参 void 方法（LeaveSave：离开搜索时把搜索文本存起来）；返回方法名列表
    static List<string> FindLeaveSaveNames(Type ss, MethodInfo getter)
    {
        var names = new List<string>();
        if (getter == null) return names;
        foreach (var m in ss.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (m.ReturnType != typeof(void) || m.GetParameters().Length != 0) continue;
            if (CallsAny(m, getter)) names.Add(m.Name);
        }
        return names;
    }

    static MethodInfo FindSelectHandler(Type ss, Type beatmap)
    {
        MethodInfo any = null;
        foreach (var m in ss.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (m.ReturnType != typeof(void)) continue;
            var ps = m.GetParameters();
            if (ps.Length != 2 || !beatmap.IsAssignableFrom(ps[1].ParameterType)) continue;
            if (ps[0].ParameterType == typeof(object)) return m;
            if (any == null && !ps[0].ParameterType.IsPrimitive) any = m;
        }
        return any;
    }

    // 选中转发方法：(Beatmap)->void，方法体读出 SongSelection 的 tree manager 字段并调用其 4 参 (Beatmap,bool,?,bool) 选中方法
    static bool FindSelect2(Type ss, Type beatmap, out MethodInfo sel2, out FieldInfo treeField)
    {
        sel2 = null; treeField = null;
        foreach (var m in ss.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        {
            if (m.ReturnType != typeof(void)) continue;
            var ps = m.GetParameters();
            if (ps.Length != 1 || !beatmap.IsAssignableFrom(ps[0].ParameterType)) continue;
            var ins = ReadIns(m);
            for (int i = 0; i < ins.Count; i++)
            {
                if (ins[i].Op != OpCodes.Ldfld) continue;
                var f = RF(m, ins[i].Token);
                if (f == null || f.DeclaringType == null) continue;
                if (f.DeclaringType != ss && !f.DeclaringType.IsAssignableFrom(ss)) continue;
                Type ft = f.FieldType;
                for (int j = i + 1; j < Math.Min(i + 10, ins.Count); j++)
                {
                    if (ins[j].Op != OpCodes.Call && ins[j].Op != OpCodes.Callvirt) continue;
                    var cm = RM(m, ins[j].Token) as MethodInfo;
                    if (cm == null || cm.IsStatic || cm.ReturnType != typeof(void)) continue;
                    var cps = cm.GetParameters();
                    if (cps.Length != 4) continue;
                    if (cps[0].ParameterType != typeof(object) && !cps[0].ParameterType.IsAssignableFrom(beatmap)) continue;
                    if (cm.DeclaringType != null && !cm.DeclaringType.IsAssignableFrom(ft)) continue;
                    sel2 = m; treeField = f;
                    return true;
                }
            }
        }
        return false;
    }

    // 在 refresh 的 IL 中，tree manager 字段之后读取的 bool 成员即「正在加载谱面」标志
    static MemberInfo FindLoadingMember(Type ss, MethodInfo refresh, FieldInfo treeField)
    {
        if (refresh == null || treeField == null) return null;
        var ins = ReadIns(refresh);
        Type ft = treeField.FieldType;
        for (int i = 0; i < ins.Count; i++)
        {
            if (ins[i].Op != OpCodes.Ldfld && ins[i].Op != OpCodes.Ldflda) continue;
            var f = RF(refresh, ins[i].Token);
            if (f == null || f != treeField) continue;
            for (int j = i + 1; j < Math.Min(i + 10, ins.Count); j++)
            {
                if (ins[j].Op == OpCodes.Ldfld || ins[j].Op == OpCodes.Ldflda)
                {
                    var bf = RF(refresh, ins[j].Token);
                    if (bf != null && bf.FieldType == typeof(bool) && bf.DeclaringType != null && bf.DeclaringType.IsAssignableFrom(ft)) return bf;
                }
                else if (ins[j].Op == OpCodes.Call || ins[j].Op == OpCodes.Callvirt)
                {
                    var pm = RM(refresh, ins[j].Token) as MethodInfo;
                    if (pm != null && !pm.IsStatic && pm.ReturnType == typeof(bool) && pm.GetParameters().Length == 0 && pm.DeclaringType != null && pm.DeclaringType.IsAssignableFrom(ft)) return pm;
                }
            }
        }
        return null;
    }

    // 模式类：含 OsuModes 枚举静态字段最多的类；取该类内被 IL 引用次数最多的静态枚举字段作为「当前模式」（已验证旧/新版都对应旧 hook 用过的那个字段）
    static FieldInfo FindModeField()
    {
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (a.IsDynamic || a.GetName().Name != "osu!") continue;
            Type[] ts;
            try { ts = a.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(x => x != null).ToArray(); }
            Type modeEnum = null;
            foreach (var t in ts)
            {
                if (t == null || !t.IsEnum) continue;
                try
                {
                    var names = Enum.GetNames(t);
                    if (names.Contains("Play") && names.Contains("SelectPlay") && names.Contains("Menu")) { modeEnum = t; break; }
                }
                catch { }
            }
            if (modeEnum == null) return null;
            Type holder = null; int bestCount = -1;
            foreach (var t in ts)
            {
                if (t == null) continue;
                int c = 0;
                try
                {
                    foreach (var f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (f.FieldType == modeEnum) c++;
                }
                catch { }
                if (c > bestCount) { bestCount = c; holder = t; }
            }
            if (holder == null || bestCount < 1) return null;
            var counts = new Dictionary<FieldInfo, int>();
            var fields = holder.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).Where(f => f.FieldType == modeEnum).ToArray();
            foreach (var f in fields) counts[f] = 0;
            foreach (var m in holder.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                foreach (var x in ReadIns(m))
                {
                    if (x.Op != OpCodes.Ldsfld && x.Op != OpCodes.Stsfld) continue;
                    var f = RF(m, x.Token);
                    if (f == null) continue;
                    int n;
                    if (counts.TryGetValue(f, out n)) counts[f] = n + 1;
                }
            }
            FieldInfo best = null; int bc = -1;
            foreach (var kv in counts) if (kv.Value > bc) { bc = kv.Value; best = kv.Key; }
            if (best != null) return best;
        }
        return null;
    }

    // ---------- setup ----------
    static void Work()
    {
        try
        {
            InitOpCodes();
            DateTime deadline = DateTime.UtcNow.AddMinutes(10);
            while (DateTime.UtcNow < deadline)
            {
                try { ssType = FindSongSelection(); } catch { ssType = null; }
                if (ssType != null) break;
                Thread.Sleep(500);
            }
            if (ssType == null) { Log("SongSelection not found, abort"); return; }
            Log("SongSelection=" + ssType.FullName);

            foreach (var m in ssType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var ps = m.GetParameters();
                if (ps.Length == 2 && ps[1].ParameterType == typeof(string) && m.ReturnType == typeof(bool))
                {
                    Log("candidate matcher: " + m.Name + "(" + TN(ps[0].ParameterType) + ", string)");
                    if (ps[0].ParameterType != typeof(string) && !ps[0].ParameterType.IsPrimitive)
                        matcherMethod = m;
                }
            }
            if (matcherMethod == null) { Log("no matcher candidate, abort"); return; }
            beatmapType = matcherMethod.GetParameters()[0].ParameterType;
            md5Field = beatmapType.GetField("#=zzeiYkIvhxE_anB2E2w==", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Log("md5Field=" + (md5Field == null ? "auto(lazy)" : "old-name"));

            FieldInfo autoTb; MethodInfo autoGetter;
            MethodInfo autoRefresh = FindRefreshByStructure(ssType, out autoTb, out autoGetter);
            if (autoRefresh != null)
            {
                refreshMethod = autoRefresh; tbField = autoTb; getterMethod = autoGetter;
                Log("auto refresh=" + refreshMethod.Name + " tb=" + tbField.Name + " getter=" + getterMethod.Name);
            }
            else
            {
                tbField = ssType.GetField("#=z6Sa2psaDuy99", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (tbField != null)
                {
                    Type tbType = tbField.FieldType;
                    getterMethod = tbType.GetMethod("#=zVSGQcFE=", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (getterMethod == null)
                    {
                        var prop = tbType.GetProperty("Text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (prop != null) getterMethod = prop.GetGetMethod(true);
                    }
                }
                refreshMethod = ssType.GetMethod("#=z4l60fR8=", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly, null, new[] { typeof(bool) }, null);
                Log("fallback(old-name) refresh=" + (refreshMethod == null ? "NOT FOUND" : refreshMethod.Name) + " tb=" + (tbField == null ? "NOT FOUND" : tbField.Name) + " getter=" + (getterMethod == null ? "NOT FOUND" : getterMethod.Name));
            }
            if (getterMethod == null) { Log("textbox getter not found, abort"); return; }
            if (refreshMethod == null) { Log("refresh method not found, abort"); return; }

            leaveSaveNames.Clear();
            foreach (var n in FindLeaveSaveNames(ssType, getterMethod)) if (!leaveSaveNames.Contains(n)) leaveSaveNames.Add(n);
            if (leaveSaveNames.Count == 0) leaveSaveNames.Add(LeaveSaveMethod);
            Log("leaveSave=" + string.Join(",", leaveSaveNames.ToArray()));

            selectMethod = FindSelectHandler(ssType, beatmapType);
            if (selectMethod == null) selectMethod = ssType.GetMethod("#=zf1ZvroT7kWXFbDldswCh0J7DjJKGBGiqjg==", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            select2Method = null; treeMgrField = null;
            if (!FindSelect2(ssType, beatmapType, out select2Method, out treeMgrField))
            {
                select2Method = ssType.GetMethod("#=z5emUyfQ=", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly, null, new[] { beatmapType }, null);
                treeMgrField = ssType.GetField("#=z9SKqesSyPGuj7WStlw==", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            }
            Log("selectMethod=" + (selectMethod == null ? "NOT FOUND" : selectMethod.Name) + " select2=" + (select2Method == null ? "NOT FOUND" : select2Method.Name) + " treeMgr=" + (treeMgrField == null ? "NOT FOUND" : treeMgrField.Name));

            loadingMember = null;
            if (treeMgrField != null)
            {
                loadingMember = FindLoadingMember(ssType, refreshMethod, treeMgrField);
                if (loadingMember == null)
                {
                    Type tm = treeMgrField.FieldType;
                    var p = tm.GetProperty("#=zsJUL5f6snypa", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (p != null && p.CanRead) loadingMember = p;
                    else
                    {
                        var f2 = tm.GetField("#=zsJUL5f6snypa", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (f2 != null) loadingMember = f2;
                    }
                }
            }
            Log("loadingMember=" + (loadingMember == null ? "NOT FOUND" : loadingMember.Name));

            modeField = FindModeField();
            if (modeField == null)
            {
                try
                {
                    Type st = null;
                    foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (a.IsDynamic || a.GetName().Name != "osu!") continue;
                        try { st = a.GetType("#=zm6VPhZOOuFJllBS_MQ=="); } catch { }
                        if (st != null) break;
                    }
                    if (st != null) modeField = st.GetField("#=zFbIkQN8=", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
                catch { }
            }
            Log("modeField=" + (modeField == null ? "NOT FOUND" : (modeField.DeclaringType.Name + "." + modeField.Name)));

            var harmony = new Harmony("furo.oscoll.hook");
            Log("tree filter mode: refresh/select patches only");
            harmony.Patch(refreshMethod,
                prefix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("RefreshPrefix", BindingFlags.Static | BindingFlags.Public)),
                postfix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("RefreshPostfix", BindingFlags.Static | BindingFlags.Public)));
            Log("patched refresh " + refreshMethod.Name);
            if (selectMethod != null)
            {
                harmony.Patch(selectMethod, prefix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("SelectPrefix", BindingFlags.Static | BindingFlags.Public)));
                Log("patched select " + selectMethod.Name);
            }
            if (select2Method != null)
            {
                harmony.Patch(select2Method, prefix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("SelectPrefix", BindingFlags.Static | BindingFlags.Public)));
                Log("patched select2 " + select2Method.Name);
            }

            patched = true;
            Log("ALL PATCHED");
            CursorTracker.Start(() => lastStatePlaying, Log, FieldAndCallTokens);
        }
        catch (Exception e) { Log("Work FATAL " + e); }
    }

    // 自检：加载指定 osu!.exe，打印结构自动识别的结果（不安装 Harmony patch）
    public static string SelfTest(string exePath)
    {
        var sb = new StringBuilder();
        try
        {
            InitOpCodes();
            var asm = Assembly.LoadFrom(exePath);
            sb.AppendLine("asm=" + asm.GetName().Name + " " + asm.GetName().Version);
            Type sst = FindSongSelection();
            sb.AppendLine("SongSelection=" + (sst == null ? "null" : sst.FullName));
            if (sst == null) return sb.ToString();
            MethodInfo matcher = null;
            foreach (var m in sst.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var ps = m.GetParameters();
                if (ps.Length == 2 && ps[1].ParameterType == typeof(string) && m.ReturnType == typeof(bool) && ps[0].ParameterType != typeof(string) && !ps[0].ParameterType.IsPrimitive)
                    matcher = m;
            }
            sb.AppendLine("matcher=" + (matcher == null ? "null" : matcher.Name));
            if (matcher == null) return sb.ToString();
            Type bmt = matcher.GetParameters()[0].ParameterType;
            FieldInfo tf; MethodInfo gg;
            MethodInfo rf = FindRefreshByStructure(sst, out tf, out gg);
            sb.AppendLine("refresh=" + (rf == null ? "null" : rf.Name) + " tb=" + (tf == null ? "null" : tf.Name) + " getter=" + (gg == null ? "null" : gg.Name));
            if (gg != null)
            {
                var ls = FindLeaveSaveNames(sst, gg);
                sb.AppendLine("leaveSave=" + string.Join(",", ls.ToArray()));
            }
            var sel = FindSelectHandler(sst, bmt);
            sb.AppendLine("select=" + (sel == null ? "null" : sel.Name));
            MethodInfo sel2; FieldInfo tree;
            bool ok = FindSelect2(sst, bmt, out sel2, out tree);
            sb.AppendLine("select2=" + (sel2 == null ? "null" : sel2.Name) + " tree=" + (tree == null ? "null" : tree.Name));
            if (rf != null && tree != null)
            {
                var lm = FindLoadingMember(sst, rf, tree);
                sb.AppendLine("loading=" + (lm == null ? "null" : lm.Name));
            }
            var mf = FindModeField();
            sb.AppendLine("mode=" + (mf == null ? "null" : (mf.DeclaringType.Name + "." + mf.Name)));
        }
        catch (Exception e) { sb.AppendLine("ERR " + e); }
        return sb.ToString();
    }

    static bool IsLoading(object __instance)
    {
        try
        {
            if (treeMgrField == null || loadingMember == null) return false;
            object mgr = treeMgrField.GetValue(__instance);
            if (mgr == null) return false;
            object v = loadingMember is PropertyInfo ? ((PropertyInfo)loadingMember).GetValue(mgr, null) : ((FieldInfo)loadingMember).GetValue(mgr);
            return v is bool && (bool)v;
        }
        catch { return false; }
    }

    // ---------- Harmony patches ----------
    static bool IsLeaveSaveCaller()
    {
        try
        {
            var st = new StackTrace(false);
            int max = Math.Min(st.FrameCount, 10);
            for (int i = 0; i < max; i++)
            {
                var fm = st.GetFrame(i);
                if (fm == null) continue;
                var m = fm.GetMethod();
                if (m != null && (m.Name == LeaveSaveMethod || leaveSaveNames.Contains(m.Name))) return true;
            }
        }
        catch { }
        return false;
    }

    static string GetMd5(object bm)
    {
        try
        {
            if (bm == null) return "";
            var f = md5Field;
            if (f != null)
            {
                string v = f.GetValue(bm) as string;
                if (!string.IsNullOrEmpty(v)) return v.ToLowerInvariant();
            }
            // fallback: first 32-hex string field
            foreach (var fi in beatmapType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (fi.FieldType != typeof(string)) continue;
                try
                {
                    string s = fi.GetValue(bm) as string;
                    if (string.IsNullOrEmpty(s) || s.Length != 32) continue;
                    bool hex = true;
                    foreach (char c in s) { if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) { hex = false; break; } }
                    if (hex) { md5Field = fi; return s.ToLowerInvariant(); }
                }
                catch { }
            }
        }
        catch { }
        return "";
    }

    public static void SelectPrefix(object __instance, object[] __args)
    {
        try
        {
            if (!patched || __args == null || beatmapType == null) return;
            object bm = null;
            for (int i = 0; i < __args.Length; i++)
            {
                object a = __args[i];
                if (a != null && beatmapType.IsInstanceOfType(a)) { bm = a; break; }
            }
            if (bm == null) return;
            string md5 = GetMd5(bm);
            if (string.IsNullOrEmpty(md5)) return;
            if (md5 == lastSelectedMd5) return;
            lastSelectedMd5 = md5;
            try
            {
                File.WriteAllText(selectedPath, "md5=" + md5 + "\n", Encoding.ASCII);
            }
            catch (Exception e) { LogOnce("write selected error " + e.Message); }
            Log("selected md5=" + md5);
        }
        catch { }
    }

    public static void RefreshPrefix(object __instance, ref bool __0)
    {
        try
        {
            if (!patched) return;
            bool en, pend; object applied;
            lock (StateLock) { en = filterEnabled; pend = pending; applied = appliedInstance; }
            if (IsLoading(__instance)) return;
            if (!en)
            {
                bool need = pend || !ReferenceEquals(applied, null) || treeFilterApplied;
                if (!need) return;
                lock (StateLock)
                {
                    pending = false;
                    appliedInstance = null;
                    ssInstance = __instance;
                }
                if (!__0) __0 = true;
                Log("force refresh enabled=False (inst=" + (__instance == null ? "null" : "ok") + ")");
                return;
            }
            lock (StateLock)
            {
                pending = false;
                appliedInstance = __instance;
                ssInstance = __instance;
            }
            if (!__0) __0 = true;
            if (pend) Log("force refresh enabled=True (inst=" + (__instance == null ? "null" : "ok") + ")");
        }
        catch (Exception e) { LogOnce("RefreshPrefix error " + e.Message); }
    }

    public static void RefreshPostfix(object __instance)
    {
        try
        {
            if (!patched) return;
            bool en;
            lock (StateLock) { en = filterEnabled; }
            if (en) ApplyTreeFilter(__instance);
            else if (treeFilterApplied) ResetTreeFilter(__instance);
        }
        catch (Exception e) { LogOnce("RefreshPostfix error " + e.Message); }
    }

    static void EnsureTreeRefs(Type treeType)
    {
        if (treeItemsField != null) return;
        try
        {
            treeItemsField = treeType.GetField("#=zVwh3nWY48gzs", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            treeApplyMethod = treeType.GetMethod("#=zPu6j3Sg=", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, Type.EmptyTypes, null);
            treeScrollMethod = treeType.GetMethod("#=zN4SyYwmvNcNv", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(double) }, null);
            treeCountMethod = ssType == null ? null : ssType.GetMethod("#=zeqkbD8PSX$3h", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, new[] { typeof(int) }, null);
            if (treeItemsField != null)
            {
                Type lt = treeItemsField.FieldType;
                if (lt.IsGenericType) treeItemType = lt.GetGenericArguments()[0];
            }
            if (treeItemType != null)
            {
                treeHideField = treeItemType.GetField("#=zvIxL3meerOBd", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                treeBmField = treeItemType.GetField("#=zUG0ZisD5hxX8", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            }
            Log("tree refs: items=" + (treeItemsField != null) + " hide=" + (treeHideField != null) + " bm=" + (treeBmField != null) + " apply=" + (treeApplyMethod != null) + " scroll=" + (treeScrollMethod != null) + " count=" + (treeCountMethod != null));
        }
        catch (Exception e) { LogOnce("EnsureTreeRefs error " + e.Message); }
    }

    static void InvokeTreeUpdate(object ss, object tree, int num)
    {
        try { if (treeApplyMethod != null) treeApplyMethod.Invoke(tree, null); } catch (Exception e) { LogOnce("tree apply error " + e.Message); }
        try { if (treeScrollMethod != null) treeScrollMethod.Invoke(tree, new object[] { 0.0 }); } catch { }
        try { if (treeCountMethod != null) treeCountMethod.Invoke(ss, new object[] { num }); } catch (Exception e) { LogOnce("tree count error " + e.Message); }
    }

    static void ApplyTreeFilter(object ss)
    {
        if (treeMgrField == null) return;
        object tree = treeMgrField.GetValue(ss);
        if (tree == null) return;
        EnsureTreeRefs(tree.GetType());
        if (treeItemsField == null || treeHideField == null) return;
        IList items = treeItemsField.GetValue(tree) as IList;
        if (items == null) return;
        HashSet<string> set;
        lock (StateLock) set = new HashSet<string>(filterSet, StringComparer.OrdinalIgnoreCase);
        int num = 0;
        foreach (object it in items)
        {
            object bm = null;
            try { if (treeBmField != null) bm = treeBmField.GetValue(it); } catch { }
            if (bm == null) continue;
            bool hide = true;
            try
            {
                string md5 = GetMd5(bm);
                if (!string.IsNullOrEmpty(md5) && set.Contains(md5)) hide = false;
            }
            catch { }
            try { treeHideField.SetValue(it, hide); } catch { }
            if (!hide) num++;
        }
        treeFilterApplied = true;
        InvokeTreeUpdate(ss, tree, num);
    }

    static void ResetTreeFilter(object ss)
    {
        if (treeMgrField == null) { treeFilterApplied = false; return; }
        object tree = treeMgrField.GetValue(ss);
        if (tree == null) { treeFilterApplied = false; return; }
        EnsureTreeRefs(tree.GetType());
        if (treeItemsField == null || treeHideField == null) { treeFilterApplied = false; return; }
        string text = "";
        try { if (getterMethod != null) text = (getterMethod.Invoke(ss, null) as string) ?? ""; } catch { }
        if (text.Length > 0) { treeFilterApplied = false; return; }
        IList items = treeItemsField.GetValue(tree) as IList;
        if (items == null) { treeFilterApplied = false; return; }
        int num = 0;
        foreach (object it in items)
        {
            try { treeHideField.SetValue(it, false); } catch { }
            object bm = null;
            try { if (treeBmField != null) bm = treeBmField.GetValue(it); } catch { }
            if (bm != null) num++;
        }
        treeFilterApplied = false;
        InvokeTreeUpdate(ss, tree, num);
    }
}
