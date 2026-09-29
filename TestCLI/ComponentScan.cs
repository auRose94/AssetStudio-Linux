// TestCLI/ComponentScan.cs
// Census of all components in a prefab bundle: what exists, which scripts are attached,
// and full UI (Canvas) subtree dumps. Read-only — no export.
//
// Usage:
//   TestCLI --scan-components <bundle> [monoscripts_bundle]

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio;
using ASObj = AssetStudio.Object;

class ComponentScan
{
    static Dictionary<long, ASObj> byId = new Dictionary<long, ASObj>();
    static Dictionary<long, int> classIdByPath = new Dictionary<long, int>();

    static string TypeName(ASObj o)
    {
        if (o == null) return "?null";
        var id = (int)o.type;
        var enumName = Enum.GetName(typeof(ClassIDType), id);
        var cls = o.GetType().Name;
        if (enumName != null && cls == "Object") return $"{enumName}#{id}";
        if (cls == "Object") return $"?classID{id}";
        return cls;
    }

    static string CompKey(ASObj c)
    {
        if (c is MonoBehaviour mb && mb.m_Script != null && mb.m_Script.TryGet(out var ms) && ms != null)
            return "Mono:" + (string.IsNullOrEmpty(ms.m_Name) ? "?" : ms.m_Name);
        return TypeName(c);
    }

    static Transform GetTransform(GameObject go)
    {
        foreach (var pptr in go.m_Components ?? Array.Empty<PPtr<Component>>())
            if (pptr.TryGet(out var c) && c is Transform t) return t;
        return null;
    }

    static GameObject GoOf(Transform t)
    {
        if (t == null || !t.m_GameObject.TryGet(out var go)) return null;
        return go;
    }

    // ---- Focused dump: TypeTree + one live instance of a MonoScript (proves field readability) ----
    public static void DumpMonoFields(string[] bundlePaths, string scriptName)
    {
        var am = new AssetsManager();
        foreach (var p in bundlePaths)
            if (File.Exists(p)) am.LoadFiles(p);

        // Find one MonoBehaviour instance whose script is named `scriptName`.
        ASObj instance = null;
        int targetClassId = -1;
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is MonoBehaviour mb && mb.m_Script != null && mb.m_Script.TryGet(out var ms) && ms != null && ms.m_Name == scriptName)
                {
                    instance = o;
                    targetClassId = o.serializedType?.classID ?? -1;
                    break;
                }
        if (instance == null) { Console.WriteLine($"script '{scriptName}' not found"); return; }

        var st = instance.serializedType;
        Console.WriteLine($"=== TypeTree: {scriptName} (classID={targetClassId}, asm={st?.m_AsmName}) ===");
        if (st?.m_Type?.m_Nodes != null)
            foreach (var n in st.m_Type.m_Nodes.Where(n => n.m_Level <= 2))
                Console.WriteLine($"{new string(' ', n.m_Level * 2)}{n.m_Name,-35} {n.m_Type,-18} size={n.m_ByteSize}");

        // Parse one real instance with the generic TypeTree reader.
        try
        {
            var fields = instance.ToType();
            Console.WriteLine($"\n=== Instance values (pathID={instance.m_PathID}) ===");
            foreach (System.Collections.DictionaryEntry kv in fields)
                Console.WriteLine($"  {kv.Key,-35} = {FormatVal(kv.Value)}");

            // Also dump every component on the owning GameObject (incl. RectTransform).
            var goRef = (System.Collections.Specialized.OrderedDictionary)fields["m_GameObject"];
            long goPathId = (long)(goRef["m_PathID"] as long? ?? 0);
            ASObj go = null;
            foreach (var f in am.assetsFileList)
                foreach (var o in f.Objects)
                    if (o.m_PathID == goPathId && o is GameObject) { go = o; break; }
            if (go != null)
            {
                Console.WriteLine($"\n=== Components on GO '{((GameObject)go).m_Name}' ===");
                foreach (var pptr in ((GameObject)go).m_Components ?? Array.Empty<PPtr<Component>>())
                {
                    Component c = null;
                    if (!pptr.TryGet(out c)) continue;
                    var cf = c.ToType();
                    Console.WriteLine($"--- {c.GetType().Name} (pathID={c.m_PathID})");
                    foreach (System.Collections.DictionaryEntry kv in cf)
                        Console.WriteLine($"  {kv.Key,-35} = {FormatVal(kv.Value)}");
                }
            }
        }
        catch (Exception e) { Console.WriteLine("[error] ToType failed: " + e.Message); }
    }

    static string FormatVal(object v)
    {
        if (v == null) return "?";
        if (v is System.Collections.Specialized.OrderedDictionary d)
            return "{" + string.Join(", ", d.Cast<System.Collections.DictionaryEntry>().Select(e => $"{e.Key}={FormatVal(e.Value)}")) + "}";
        if (v is object[] arr) return "[" + string.Join(",", arr.Select(FormatVal)) + "]";
        return v.ToString();
    }

    // ---- Generic dump: any object by pathID via ToType() ----
    public static void DumpObject(string[] bundlePaths, long pathId)
    {
        var am = new AssetsManager();
        foreach (var p in bundlePaths)
            if (File.Exists(p)) am.LoadFiles(p);

        ASObj target = null;
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o.m_PathID == pathId) { target = o; break; }
        if (target == null) { Console.WriteLine($"pathID {pathId} not found"); return; }

        var st = target.serializedType;
        Console.WriteLine($"=== Object: classID={st?.classID} type={target.GetType().Name} pathID={pathId} ===");
        try
        {
            var fields = target.ToType();
            foreach (System.Collections.DictionaryEntry kv in fields)
                Console.WriteLine($"  {kv.Key,-35} = {FormatVal(kv.Value)}");
        }
        catch (Exception e) { Console.WriteLine("[error] ToType failed: " + e.Message); }
    }

    public static void Run(string[] bundlePaths)
    {
        var am = new AssetsManager();
        foreach (var p in bundlePaths)
        {
            if (!File.Exists(p)) { Console.WriteLine($"[warn] missing: {p}"); continue; }
            try { am.LoadFiles(p); Console.WriteLine($"loaded: {Path.GetFileName(p)}"); }
            catch (Exception e) { Console.WriteLine($"[warn] {Path.GetFileName(p)}: {e.Message}"); }
        }

        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                byId.TryAdd(o.m_PathID, o);

        // ---- 1. Component census across all GameObjects ----
        // Pre-pass: global pathID -> classID, so references that don't resolve to a typed
        // Component (e.g. Canvas, which AssetStudio parses as base Object) can still be labeled.
        classIdByPath.Clear();
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (!classIdByPath.ContainsKey(o.m_PathID)) classIdByPath[o.m_PathID] = (int)o.type;

        var compCount = new Dictionary<string, int>();
        var goComps = new Dictionary<long, List<string>>();
        var goNames = new Dictionary<long, string>();
        var canvasGos = new List<GameObject>();
        int goTotal = 0;
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is GameObject go && go.m_Components != null)
                {
                    goTotal++;
                    var list = new List<string>();
                    foreach (var pptr in go.m_Components)
                    {
                        Component c = null;
                        try { pptr.TryGet(out c); } catch { }
                        string key;
                        if (c != null)
                            key = CompKey(c);
                        else if (pptr.m_PathID != 0 && classIdByPath.TryGetValue(pptr.m_PathID, out var cid))
                            key = cid == 223 ? "Canvas#223" : $"?classID{cid}";
                        else
                            key = "?null";
                        list.Add(key);
                        compCount[key] = compCount.GetValueOrDefault(key, 0) + 1;
                    }
                    goComps[go.m_PathID] = list;
                    goNames[go.m_PathID] = go.m_Name;
                    if (list.Any(s => s.StartsWith("Canvas#") || s == "Canvas")) canvasGos.Add(go);
                }

        Console.WriteLine($"=== Component census ({goTotal} GameObjects across {am.assetsFileList.Count} files) ===");
        foreach (var kv in compCount.OrderByDescending(kv => kv.Value))
            Console.WriteLine($"  {kv.Key,-50} {kv.Value,6}");

        // ---- 2a. Where do Canvas objects live, and are they attached? ----
        Console.WriteLine("\n=== Canvas (classID 223) object locations ===");
        var canvasIds = classIdByPath.Where(kv => kv.Value == 223).Select(kv => kv.Key).ToHashSet();
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if ((int)o.type == 223) Console.WriteLine($"  {System.IO.Path.GetFileName(f.originalPath)} pathID={o.m_PathID}");
        int attached = 0;
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is GameObject go2 && go2.m_Components != null)
                    foreach (var pptr in go2.m_Components)
                        if (canvasIds.Contains(pptr.m_PathID)) { attached++; Console.WriteLine($"  attached: GO '{go2.m_Name}' pathID={go2.m_PathID} -> canvas pathID={pptr.m_PathID}"); }
        Console.WriteLine($"  total Canvas objects: {canvasIds.Count}, attached to loaded GOs: {attached}");

        // ---- 2. UI trees: every GO carrying a Canvas component ----
        Console.WriteLine($"\n=== UI Canvases ({canvasGos.Count}) ===");
        foreach (var cgo in canvasGos)
        {
            // Walk up to the topmost loaded ancestor for context (prefab root).
            string rootName = cgo.m_Name;
            var rt = GetTransform(cgo);
            while (rt != null && rt.m_Father != null && rt.m_Father.TryGet(out var ft))
            {
                var fgo = GoOf(ft);
                if (fgo == null) break;
                rootName = fgo.m_Name;
                rt = GetTransform(fgo);
            }
            Console.WriteLine($"--- Canvas under topmost ancestor: {rootName} ---");
            DumpUiTree(cgo, 0);
        }

        // ---- 3. RectTransform-only GOs outside canvases (UI fragments / prefabs) ----
        var rtOnly = goComps.Where(kv => kv.Value.Contains("RectTransform") && !kv.Value.Any(s => s.StartsWith("Canvas#")))
                            .Count();
        Console.WriteLine($"\n=== GameObjects with RectTransform but no Canvas: {rtOnly} ===");

        // ---- 4. Sample GOs carrying unknown (script-derived) class IDs ----
        int unknownTotal = goComps.Count(kv => kv.Value.Any(s => s.StartsWith("?classID")));
        var unknown = goComps.Where(kv => kv.Value.Any(s => s.StartsWith("?classID")))
                             .Take(15).ToList();
        Console.WriteLine($"\n=== Sample GameObjects with script-derived components ({unknownTotal} total) ===");
        foreach (var kv in unknown)
            Console.WriteLine($"  {goNames[kv.Key],-35} [{string.Join(", ", kv.Value)}]");

        // ---- 5. Distinct MonoScript inventory from the monoscripts bundle ----
        var scripts = new Dictionary<string, int>();
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o is MonoBehaviour mb && mb.m_Script != null && mb.m_Script.TryGet(out var ms) && ms != null)
                    scripts[ms.m_Name ?? "?"] = scripts.GetValueOrDefault(ms.m_Name ?? "?", 0) + 1;
        Console.WriteLine($"\n=== MonoBehaviours by script ({scripts.Count} distinct, {scripts.Values.Sum()} instances) ===");
        foreach (var kv in scripts.OrderByDescending(kv => kv.Value))
            Console.WriteLine($"  {kv.Key,-50} {kv.Value,6}");
    }

    static void DumpUiTree(GameObject go, int depth)
    {
        var comps = goCompsLocal(go);
        Console.WriteLine($"{new string(' ', depth * 2)}{go.m_Name} [{string.Join(", ", comps)}]");
        var t = GetTransform(go);
        if (t?.m_Children == null) return;
        foreach (var cp in t.m_Children)
        {
            if (!cp.TryGet(out var ct)) continue;
            var cgo = GoOf(ct);
            if (cgo != null) DumpUiTree(cgo, depth + 1);
        }
    }

    static List<string> goCompsLocal(GameObject go)
    {
        var list = new List<string>();
        foreach (var pptr in go.m_Components ?? Array.Empty<PPtr<Component>>())
        {
            Component c = null;
            try { pptr.TryGet(out c); } catch { }
            string key;
            if (c != null)
                key = CompKey(c);
            else if (pptr.m_PathID != 0 && classIdByPath.TryGetValue(pptr.m_PathID, out var cid))
                key = cid == 223 ? "Canvas#223" : $"?classID{cid}";
            else
                key = "?null";
            list.Add(key);
        }
        return list;
    }
}
