// TestCLI/UiExporter.cs
// Unity uGUI -> Godot .tscn static exporter (Phase 1).
//
// Usage:
//   TestCLI --export-ui <outDir> [--design W H] [--res PREFIX] <bundle...>
//
// Mapping (static, no runtime logic):
//   Canvas              -> CanvasLayer + full-rect Control root
//   RectTransform       -> anchors/offsets/pivot_offset. Exact for point anchors;
//                          stretched elements are baked at the design resolution.
//   Image / RawImage    -> TextureRect (+ sprite PNG export, MD5-10 dedup)
//   TextMeshProUGUI     -> Label (text, font size, color, alignment)
//   Button              -> Godot Button (flat); target graphic becomes a _Graphic child
//   H/V LayoutGroup     -> children repositioned with a simple stacking approximation
//   CanvasGroup         -> modulate alpha on the node
//
// uGUI rect math (parent rect P, unity y-up):
//   anchor box  = lerp(P edges by anchorMin/anchorMax)
//   final size  = stretched box size + sizeDelta
//   pivot pos   = box center + anchoredPosition
//   left/top    = pivot pos - size * pivot (y flipped for Godot, y-down from top-left)

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using AssetStudio;
using ASObj = AssetStudio.Object;

class UiExporter
{
    struct Color4 { public float R, G, B, A; }
    struct RectF  { public float X, Y, W, H; }   // top-left origin, y-down, design px

    class RTData
    {
        public (float x, float y) AnchorMin, AnchorMax, Pivot, SizeDelta, AnchoredPos;
    }

    class UINode
    {
        public GameObject Go;
        public string Name = "node";
        public bool HasRT;
        public RTData RT;
        public RectF Rect;                       // computed in design px
        public RectF ParentRectForEmit;         // parent rect used when emitting anchors
        public bool ForceFullRect;              // canvas roots / _Graphic pseudo-nodes
        public string AnchorBlock = "";         // precomputed anchor/offset text

        public bool IsCanvas;                    // this GO carries a Canvas component
        public int CanvasRenderMode;             // 0=overlay, 1=world, 2=camera
        public bool HasButton, HasImage, HasRawImage, HasTmp;
        public Sprite ImageSprite;
        public Texture2D RawTexture;
        public Color4 ImgColor = new() { R = 1, G = 1, B = 1, A = 1 };
        public int ImgType;                      // 0 none, 1 simple, 2 sliced, 3 tiled, 4 filled
        public float FillAmount = 1f;
        public string TmpText = "";
        public int TmpFontSize = 14;
        public Color4 TmpColor = new() { R = 1, G = 1, B = 1, A = 1 };
        public int HAlign, VAlign;               // mapped to godot 0..2 (left/center/right, top/center/bottom)
        public bool ChildControlWidth, ChildControlHeight, ChildForceExpandWidth, ChildForceExpandHeight;
        public bool RaycastTarget = true;        // Unity Graphic.m_RaycastTarget: blocks UI raycasts
        public Vector4 SpriteBorder;             // sliced sprite border (l, b, r, t) in px
        public bool IsInactive;                  // GameObject m_IsActive == 0
        public bool IsHLayout, IsVLayout;
        public float Spacing;
        public (float l, float t, float r, float b) Padding;
        public int ChildAlign = 0;               // uGUI TextAnchor 0..8
        public float GroupAlpha = 1f;            // from CanvasGroup if present
        public List<string> OtherScripts = new();
        public List<UINode> Children = new();
    }

    class Ctx
    {
        public string OutDir, TexDir, ResPrefix;
        public int DesignW = 1024, DesignH = 576;
        // texture dedup (MD5-10 convention shared with GlbExtractor)
        public Dictionary<string, string> HashToPath = new(StringComparer.OrdinalIgnoreCase);
        public int NodesExported, TexturesWritten, TexturesDeduped, Canvases, Roots;
        public HashSet<string> UsedFileNames = new(StringComparer.Ordinal); // global .tscn name dedup
    }

    class Emitter
    {
        public Ctx Ctx;
        public StringBuilder Sb = new();
        public int ExtCounter;
        public List<(string ResId, string Path)> ExtTextures = new();
        public Dictionary<string, string> UsedNames = new(StringComparer.Ordinal); // "parent|name" -> name
        public Dictionary<long, string> SpriteResId = new();   // sprite pathID -> ext id (per tscn)
        public Dictionary<string, string> HashToResId = new(); // md5-10 -> ext id (per tscn)

        public string AddTexture(string resPath)
        {
            ExtCounter++;
            var id = "tex_" + ExtCounter;
            ExtTextures.Add((id, resPath));
            return id;
        }
    }

    // ================= ToType() field readers =================

    static float F(OrderedDictionary d, string key, float def = 0f)
    {
        if (d == null || !d.Contains(key)) return def;
        switch (d[key])
        {
            case float f: return f;
            case double dd: return (float)dd;
            case int i: return i;
            case long l: return (float)l;
            case short s: return s;
            default: return def;
        }
    }

    static int I(OrderedDictionary d, string key, int def = 0)
    {
        if (d == null || !d.Contains(key)) return def;
        switch (d[key])
        {
            case int i: return i;
            case long l: return (int)l;
            case float f: return (int)f;
            case double dd: return (int)dd;
            case short s: return s;
            case bool b: return b ? 1 : 0;   // typetree bools (e.g. m_IsActive)
            default: return def;
        }
    }

    static bool B(OrderedDictionary d, string key, bool def = false)
    {
        if (d == null || !d.Contains(key)) return def;
        switch (d[key])
        {
            case bool b: return b;
            case int i: return i != 0;
            case long l: return l != 0;
            default: return def;
        }
    }

    static string S(OrderedDictionary d, string key)
    {
        if (d == null || !d.Contains(key)) return null;
        return d[key] as string;
    }

    static (float x, float y)? Vec2(OrderedDictionary d, string key)
    {
        if (d == null || !d.Contains(key)) return null;
        var v = d[key];
        if (v is OrderedDictionary od && od.Contains("x") && od.Contains("y"))
            return (F(od, "x"), F(od, "y"));
        return null;
    }

    static Color4? Color4Of(OrderedDictionary d, string key)
    {
        if (d == null || !d.Contains(key)) return null;
        var v = d[key];
        if (v is OrderedDictionary od && od.Contains("r") && od.Contains("a"))
            return new Color4 { R = F(od, "r"), G = F(od, "g"), B = F(od, "b"), A = F(od, "a") };
        return null;
    }

    static (int fileID, long pathID)? PPtrId(OrderedDictionary d, string key)
    {
        if (d == null || !d.Contains(key)) return null;
        var v = d[key];
        if (!(v is OrderedDictionary od)) return null;
        int fid = 0; long pid = 0; bool hasF = false, hasP = false;
        foreach (var k in new[] { "m_FileID", "fileID" })
            if (od.Contains(k))
                switch (od[k])
                {
                    case int i: fid = i; hasF = true; break;
                    case long l: fid = (int)l; hasF = true; break;
                }
        foreach (var k in new[] { "m_PathID", "pathID" })
            if (od.Contains(k))
                switch (od[k])
                {
                    case long l: pid = l; hasP = true; break;
                    case int i: pid = i; hasP = true; break;
                }
        if (!hasF && !hasP) return null;
        return (fid, pid);
    }

    // ================= PPtr resolution (mirrors PPtr.TryGetAssetsFile) =================

    static ASObj ResolvePPtr(SerializedFile sourceFile, int fileID, long pathID)
    {
        if (pathID == 0 || fileID < 0) return null;
        var am = sourceFile.assetsManager;
        SerializedFile target = sourceFile;
        if (fileID > 0)
        {
            if (fileID - 1 >= sourceFile.m_Externals.Count) return null;
            var name = sourceFile.m_Externals[fileID - 1].fileName;
            target = am.assetsFileList.FirstOrDefault(f => f.fileName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (target == null) return null;
        }
        return target.ObjectsDic.TryGetValue(pathID, out var o) ? o : null;
    }

    static Transform GetTransform(GameObject go)
    {
        foreach (var pptr in go.m_Components ?? Array.Empty<PPtr<Component>>())
            if (pptr.TryGet(out var c) && c is Transform t) return t;
        return null;
    }

    // ================= Tree building =================

    static OrderedDictionary SafeToType(ASObj o)
    {
        try { return o.ToType(); } catch { return null; }
    }

    static UINode BuildNode(GameObject go, Ctx ctx, HashSet<long> visited)
    {
        if (go == null || !visited.Add(go.m_PathID)) return null;

        var node = new UINode { Go = go, Name = SanitizeName(go.m_Name) };

        // Authored-inactive GameObjects must not emit visible (Unity keeps them
        // hidden at scene load — e.g. the menu's LOADING indicator). Read from
        // the typetree: the raw bundle layout slots an m_Tag field between
        // m_Name and m_IsActive, so byte-level reads land on the tag.
        node.IsInactive = I(SafeToType(go), "m_IsActive", 1) == 0;

        foreach (var pptr in go.m_Components ?? Array.Empty<PPtr<Component>>())
        {
            Component c;
            if (!pptr.TryGet(out c)) continue;

            if (c is RectTransform rt)
            {
                var f = SafeToType(rt);
                node.HasRT = true;
                node.RT = new RTData
                {
                    AnchorMin   = Vec2(f, "m_AnchorMin") ?? (0.5f, 0.5f),
                    AnchorMax   = Vec2(f, "m_AnchorMax") ?? (0.5f, 0.5f),
                    Pivot       = Vec2(f, "m_Pivot") ?? (0.5f, 0.5f),
                    SizeDelta   = Vec2(f, "m_SizeDelta") ?? (100f, 100f),
                    AnchoredPos = Vec2(f, "m_AnchoredPosition") ?? (0f, 0f),
                };
            }
            else if (c is MonoBehaviour mb)
            {
                string scriptName = null;
                if (mb.m_Script != null && mb.m_Script.TryGet(out var ms)) scriptName = ms?.m_Name;
                var f = SafeToType(mb);

                switch (scriptName)
                {
                    case "Image":
                        node.HasImage = true;
                        node.ImgColor = Color4Of(f, "m_Color") ?? node.ImgColor;
                        node.ImgType = I(f, "m_Type", 1);
                        node.FillAmount = F(f, "m_FillAmount", 1f);
                        node.RaycastTarget = I(f, "m_RaycastTarget", 1) == 1;
                        var spId = PPtrId(f, "m_Sprite");
                        if (spId != null)
                        {
                            node.ImageSprite = ResolvePPtr(mb.assetsFile, spId.Value.fileID, spId.Value.pathID) as Sprite;
                            if (node.ImageSprite != null)
                                node.SpriteBorder = node.ImageSprite.m_Border;   // (l, b, r, t)
                        }
                        break;

                    case "RawImage":
                        node.HasRawImage = true;
                        node.ImgColor = Color4Of(f, "m_Color") ?? node.ImgColor;
                        node.RaycastTarget = I(f, "m_RaycastTarget", 1) == 1;
                        var txId = PPtrId(f, "m_Texture");
                        if (txId != null)
                            node.RawTexture = ResolvePPtr(mb.assetsFile, txId.Value.fileID, txId.Value.pathID) as Texture2D;
                        break;

                    case "TextMeshProUGUI":
                        node.HasTmp = true;
                        node.TmpText = S(f, "m_text") ?? "";
                        node.TmpFontSize = I(f, "m_fontSize", 14);
                        node.TmpColor = Color4Of(f, "m_color") ?? node.TmpColor;
                        node.RaycastTarget = I(f, "m_RaycastTarget", 1) == 1;
                        // TMP alignment fields are bit flags (HorizontalAlignmentOptions / VerticalAlignmentOptions)
                        var hAlign = I(f, "m_HorizontalAlignment", 2);   // Left=1 Center=2 Right=4 Justified=8
                        var vAnchor = I(f, "m_VerticalAlignment", 512); // Top=256 Middle=512 Bottom=1024 Baseline=2048
                        node.HAlign = (hAlign & 2) != 0 ? 1 : (hAlign & 4) != 0 ? 2 : 0;      // -> godot LEFT/CENTER/RIGHT
                        node.VAlign = (vAnchor & 512) != 0 ? 1 : (vAnchor & 1024) != 0 ? 2 : 0; // -> godot TOP/CENTER/BOTTOM
                        break;

                    case "Button":
                        node.HasButton = true;
                        break;

                    case "HorizontalLayoutGroup":
                        node.IsHLayout = true;
                        node.Spacing = F(f, "m_Spacing");
                        node.ChildControlWidth = I(f, "m_ChildControlWidth", 1) == 1;
                        node.ChildControlHeight = I(f, "m_ChildControlHeight", 1) == 1;
                        node.ChildForceExpandWidth = I(f, "m_ChildForceExpandWidth", 0) == 1;
                        node.ChildForceExpandHeight = I(f, "m_ChildForceExpandHeight", 0) == 1;
                        var pad = f != null && f.Contains("m_Padding") ? (OrderedDictionary)f["m_Padding"] : null;
                        node.Padding = (F(pad, "left"), F(pad, "top"), F(pad, "right"), F(pad, "bottom"));
                        node.ChildAlign = I(f, "m_ChildAlignment", 0);
                        break;

                    case "VerticalLayoutGroup":
                        node.IsVLayout = true;
                        node.Spacing = F(f, "m_Spacing");
                        node.ChildControlWidth = I(f, "m_ChildControlWidth", 1) == 1;
                        node.ChildControlHeight = I(f, "m_ChildControlHeight", 1) == 1;
                        node.ChildForceExpandWidth = I(f, "m_ChildForceExpandWidth", 0) == 1;
                        node.ChildForceExpandHeight = I(f, "m_ChildForceExpandHeight", 0) == 1;
                        var pad2 = f != null && f.Contains("m_Padding") ? (OrderedDictionary)f["m_Padding"] : null;
                        node.Padding = (F(pad2, "left"), F(pad2, "top"), F(pad2, "right"), F(pad2, "bottom"));
                        node.ChildAlign = I(f, "m_ChildAlignment", 0);
                        break;

                    default:
                        if (!string.IsNullOrEmpty(scriptName)) node.OtherScripts.Add(scriptName);
                        break;
                }
            }
            else if (c.serializedType != null && c.serializedType.classID == 223) // Canvas (untyped in AssetStudio)
            {
                var f = SafeToType(c);
                node.IsCanvas = true;
                node.CanvasRenderMode = I(f, "m_RenderMode", 0);
            }
            else if (c.serializedType != null && c.serializedType.classID == 225) // CanvasGroup
            {
                var f = SafeToType(c);
                node.GroupAlpha = F(f, "m_Alpha", 1f);
            }
        }

        var t = GetTransform(go);
        if (t != null && t.m_Children != null)
        {
            foreach (var cp in t.m_Children)
            {
                Transform ct;
                if (!cp.TryGet(out ct)) continue;
                GameObject cgo;
                if (!ct.m_GameObject.TryGet(out cgo)) continue;
                var child = BuildNode(cgo, ctx, visited);
                if (child != null) node.Children.Add(child);
            }
        }

        return node;
    }

    // ================= Rect computation (uGUI -> design px, y-down) =================

    static RectF CalcRect(RTData rt, RectF p)
    {
        float uMinX = rt.AnchorMin.x, uMaxX = rt.AnchorMax.x;
        float uMinY = rt.AnchorMin.y, uMaxY = rt.AnchorMax.y;   // unity y-up

        float boxL = p.X + uMinX * p.W;
        float boxR = p.X + uMaxX * p.W;
        float boxT = p.Y + (1f - uMaxY) * p.H;
        float boxB = p.Y + (1f - uMinY) * p.H;

        float cx = (boxL + boxR) / 2f, cy = (boxT + boxB) / 2f;
        float w = (boxR - boxL) + rt.SizeDelta.x;
        float h = (boxB - boxT) + rt.SizeDelta.y;

        float px = cx + rt.AnchoredPos.x;
        float py = cy - rt.AnchoredPos.y;      // unity y-up -> godot y-down

        return new RectF { X = px - w * rt.Pivot.x, Y = py - h * (1f - rt.Pivot.y), W = w, H = h };
    }

    static void ComputeRects(UINode n, RectF parent)
    {
        n.Rect = (n.HasRT && n.RT != null) ? CalcRect(n.RT, parent) : parent;
        n.ParentRectForEmit = parent;

        if (!n.IsHLayout && !n.IsVLayout)
        {
            foreach (var c in n.Children) ComputeRects(c, n.Rect);
            return;
        }

        // Simple uGUI LayoutGroup approximation: stack children in order with spacing.
        var content = new RectF
        {
            X = n.Rect.X + n.Padding.l,
            Y = n.Rect.Y + n.Padding.t,
            W = Math.Max(0f, n.Rect.W - n.Padding.l - n.Padding.r),
            H = Math.Max(0f, n.Rect.H - n.Padding.t - n.Padding.b),
        };

        var sizes = n.Children.Select(c => new RectF
        {
            W = c.HasRT ? Math.Abs(c.RT.SizeDelta.x) : content.W,
            H = c.HasRT ? Math.Abs(c.RT.SizeDelta.y) : content.H,
        }).ToArray();

        float totalMain = sizes.Sum(s => n.IsHLayout ? s.W : s.H) + n.Spacing * Math.Max(0, n.Children.Count - 1);
        int ax = n.ChildAlign % 3;   // 0 left/top, 1 center/mid, 2 right/bottom
        int ay = n.ChildAlign / 3;

        float mainStart = content.X + (n.IsHLayout ? AlignOff(ax, content.W - totalMain) : AlignOff(ay, content.H - totalMain));
        float cursor = mainStart;

        for (int i = 0; i < n.Children.Count; i++)
        {
            var c = n.Children[i];
            var s = sizes[i];
            RectF r;
            if (n.IsHLayout)
                r = new RectF { X = cursor, Y = content.Y + AlignOff(ay, content.H - s.H), W = s.W, H = s.H };
            else
                r = new RectF { X = content.X + AlignOff(ax, content.W - s.W), Y = cursor, W = s.W, H = s.H };

            c.Rect = r;
            c.ParentRectForEmit = n.Rect;   // anchors still resolve against the group rect
            foreach (var gc in c.Children) ComputeRects(gc, c.Rect);
            cursor += (n.IsHLayout ? s.W : s.H) + n.Spacing;
        }

        static float AlignOff(int align, float space) => align == 0 ? 0f : align == 1 ? space / 2f : Math.Max(0f, space);
    }

    // ================= Emission helpers =================

    static string SanitizeName(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "node";
        var sb = new StringBuilder();
        foreach (var ch in s) sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        var name = sb.ToString();
        if (name.Length == 0) return "node";
        if (char.IsDigit(name[0])) name = "_" + name;
        return name;
    }

    // Ancestor GO names from the canvas up to its scene/prefab root. Canvases
    // that are the same logical object serialized in parallel packed files
    // share this path; distinct canvases (same name, different parents) don't.
    static string HierarchyPath(GameObject go)
    {
        var parts = new List<string> { go.m_Name };
        var t = GetTransform(go);
        int guard = 0;
        while (t != null && guard++ < 64)
        {
            if (!t.m_Father.TryGet(out var ft)) break;
            if (!ft.m_GameObject.TryGet(out var fgo)) break;
            parts.Add(fgo.m_Name);
            t = GetTransform(fgo);
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    static string Esc(string s)
    {
        if (s == null) return "";
        // Strip TMP rich-text markup (<#RRGGBB>, <size=..>, <b>, <color=..>…):
        // Godot Labels render it literally. Colored spans need RichTextLabel
        // (documented as future work); stripping beats printing tag garbage.
        s = System.Text.RegularExpressions.Regex.Replace(
            s, @"</?(size|color|b|i|u|s|#[0-9A-Fa-f]{3,8})[^>]*/?>", "");
        s = s.Replace("\r", "");
        var sb = new StringBuilder();
        foreach (var ch in s)
        {
            if (ch == '\\') sb.Append("\\\\");
            else if (ch == '"') sb.Append("\\\"");
            else if (ch == '\n') sb.Append("\\n");
            else if (ch != '\r') sb.Append(ch);
        }
        return sb.ToString();
    }

    static string F2(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    static string F3(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    // Builds the anchor/offset/pivot property block for a node (needs Rect + ParentRectForEmit).
    static string BuildAnchorBlock(UINode n)
    {
        var sb = new StringBuilder();
        if (n.ForceFullRect || !n.HasRT || n.RT == null)
        {
            // full-rect relative to parent: anchors 0..1, zero offsets
            sb.Append("anchor_right = 1.0\n");
            sb.Append("anchor_bottom = 1.0\n");
            return sb.ToString();
        }

        var rt = n.RT;
        float uMinX = rt.AnchorMin.x, uMaxX = rt.AnchorMax.x;
        float uMinY = rt.AnchorMin.y, uMaxY = rt.AnchorMax.y;
        var p = n.ParentRectForEmit;
        var r = n.Rect;

        sb.Append($"anchor_left = {F3(uMinX)}\n");
        sb.Append($"anchor_top = {F3(1f - uMaxY)}\n");
        sb.Append($"anchor_right = {F3(uMaxX)}\n");
        sb.Append($"anchor_bottom = {F3(1f - uMinY)}\n");

        // Godot needs all four offsets for the rect to be well-defined (point anchors
        // derive width/height from offset pairs), so always emit them.
        float offL = r.X - (p.X + uMinX * p.W);
        float offT = r.Y - (p.Y + (1f - uMaxY) * p.H);
        float offR = (r.X + r.W) - (p.X + uMaxX * p.W);
        float offB = (r.Y + r.H) - (p.Y + (1f - uMinY) * p.H);
        sb.Append($"offset_left = {F2(offL)}\n");
        sb.Append($"offset_top = {F2(offT)}\n");
        sb.Append($"offset_right = {F2(offR)}\n");
        sb.Append($"offset_bottom = {F2(offB)}\n");

        float px = r.W * rt.Pivot.x, py = r.H * (1f - rt.Pivot.y);
        if (Math.Abs(px - r.W / 2f) > 0.5f || Math.Abs(py - r.H / 2f) > 0.5f)
            sb.Append($"pivot_offset = Vector2({F2(px)}, {F2(py)})\n");

        return sb.ToString();
    }

    static void EmitNode(UINode n, string parentPath, Emitter em, bool underButton)
    {
        var ctx = em.Ctx;
        ctx.NodesExported++;

        // node type
        string type;
        if (n.IsVLayout) type = "VBoxContainer";
        else if (n.IsHLayout) type = "HBoxContainer";
        else if (n.HasButton) type = "Button";
        else if (n.HasImage && n.ImgType == 2) type = "NinePatchRect";   // Unity sliced sprite
        else if (n.HasImage || n.HasRawImage) type = "TextureRect";
        else if (n.HasTmp) type = "Label";
        else type = "Control";

        // unique sibling name
        string name = n.Name;
        for (int i = 2; em.UsedNames.ContainsKey(parentPath + "|" + name); i++)
            name = n.Name + "_" + i;
        em.UsedNames[parentPath + "|" + name] = name;

        // texture ext resource (resolved before the node block so ids stay stable)
        string texResId = null;
        if ((n.HasImage && n.ImageSprite != null) || (n.HasRawImage && n.RawTexture != null))
            texResId = GetTextureResId(n, em);

        var sb = em.Sb;
        if (n.OtherScripts.Count > 0)
            sb.AppendLine($"; unity scripts: {string.Join(", ", n.OtherScripts)}");
        if (n.IsCanvas && n.CanvasRenderMode != 0)
            sb.AppendLine($"; unity canvas render mode: {(n.CanvasRenderMode == 1 ? "WorldSpace" : "ScreenSpaceCamera")} (exported as overlay)");

        sb.AppendLine($"[node name=\"{name}\" type=\"{type}\" parent=\"{parentPath}\"]");
        sb.Append(n.AnchorBlock);
        if (n.IsInactive)
            sb.AppendLine("visible = false");

        // Unity LayoutGroup -> real Godot container: alignment + separation from
        // the serialized layout, so children are laid out at runtime instead of
        // from stale baked rects.
        if (type == "VBoxContainer" || type == "HBoxContainer")
        {
            int primary = n.IsVLayout ? n.ChildAlign / 3 : n.ChildAlign % 3;
            var align = primary == 1 ? "ALIGNMENT_CENTER" : primary == 2 ? "ALIGNMENT_END" : "ALIGNMENT_BEGIN";
            sb.AppendLine($"alignment = BoxContainer.{align}");
            if (Math.Abs(n.Spacing) > 0.001f)
                sb.AppendLine($"theme_override_constants/separation = {F2(n.Spacing)}");
        }
        // Mouse policy (Unity parity + Godot safety):
        //   containers PASS (never wall; children receive their own),
        //   buttons STOP, raycastTarget graphics STOP (Unity parity),
        //   labels + pure wrapper Controls IGNORE (text must never wall the
        //   mouse - the dead-look bug), children of buttons IGNORE.
        int mouseFilter;
        if (underButton) mouseFilter = 2;
        else if (type == "Button") mouseFilter = 0;
        else if (type == "VBoxContainer" || type == "HBoxContainer") mouseFilter = 1;
        else if (type == "Label") mouseFilter = 2;
        else if (type == "TextureRect" || type == "NinePatchRect") mouseFilter = n.RaycastTarget ? 0 : 2;
        else mouseFilter = 2;
        sb.AppendLine($"mouse_filter = {mouseFilter}");

        if (type == "Button")
        {
            sb.AppendLine("flat = true");
            underButton = true;
        }

        if (n.HasTmp && type == "Label")
        {
            sb.AppendLine($"text = \"{Esc(n.TmpText)}\"");
            if (n.TmpFontSize > 0) sb.AppendLine($"theme_override_font_sizes_normal = {n.TmpFontSize}");
            sb.AppendLine($"theme_override_font_alignment_horizontal = {Math.Clamp(n.HAlign, 0, 2)}");
            sb.AppendLine($"theme_override_font_alignment_vertical = {Math.Clamp(n.VAlign, 0, 2)}");
        }

        if (type == "NinePatchRect" && texResId != null)
        {
            sb.AppendLine($"texture = ExtResource(\"{texResId}\")");
            // Unity sliced sprite borders (l, b, r, t) map straight to Godot's
            // NinePatchRect patch margins (px of the source texture).
            sb.AppendLine($"patch_margin_left = {(int)n.SpriteBorder.X}");
            sb.AppendLine($"patch_margin_bottom = {(int)n.SpriteBorder.Y}");
            sb.AppendLine($"patch_margin_right = {(int)n.SpriteBorder.Z}");
            sb.AppendLine($"patch_margin_top = {(int)n.SpriteBorder.W}");
            if (n.ImgType == 4 && n.FillAmount < 1f) sb.AppendLine($"; unity filled sprite, fillAmount={F3(n.FillAmount)} (not applied)");
        }
        else if (type == "TextureRect" && texResId != null)
        {
            sb.AppendLine($"texture = ExtResource(\"{texResId}\")");
            sb.AppendLine("expand_mode = 1");   // EXPAND_IGNORE_SIZE: rect drives display (uGUI Fill stretch)
            if (n.ImgType == 3) sb.AppendLine("stretch_mode = 1");   // STRETCH_TILE for Unity Tiled images
            if (n.ImgType == 4 && n.FillAmount < 1f) sb.AppendLine($"; unity filled sprite, fillAmount={F3(n.FillAmount)} (not applied)");
        }

        // Unity Image/TMP color tints the element ITSELF — Godot self_modulate.
        // CanvasGroup alpha DOES cascade — Godot modulate. Keeping them apart
        // matters: writing a backdrop's black as modulate multiplied the whole
        // subtree (the 18Check's black panel blanked its own labels/buttons).
        float r = n.HasTmp ? n.TmpColor.R : n.ImgColor.R;
        float g = n.HasTmp ? n.TmpColor.G : n.ImgColor.G;
        float b = n.HasTmp ? n.TmpColor.B : n.ImgColor.B;
        float a = (n.HasTmp ? n.TmpColor.A : n.ImgColor.A);
        if (Math.Abs(r - 1f) > 0.002f || Math.Abs(g - 1f) > 0.002f || Math.Abs(b - 1f) > 0.002f || Math.Abs(a - 1f) > 0.002f)
            sb.AppendLine($"self_modulate = Color({F3(r)}, {F3(g)}, {F3(b)}, {F3(a)})");
        if (Math.Abs(n.GroupAlpha - 1f) > 0.002f)
            sb.AppendLine($"modulate = Color(1, 1, 1, {F3(n.GroupAlpha)})");


        sb.AppendLine();

        // children: button graphic first so it renders behind text
        var ordered = new List<UINode>();
        if (n.HasButton && n.HasImage)
        {
            ordered.Add(new UINode
            {
                Name = "_Graphic",
                HasImage = true,
                ImageSprite = n.ImageSprite,
                ImgColor = n.ImgColor,
                Rect = n.Rect,
                ParentRectForEmit = n.Rect,
                ForceFullRect = true,
                RaycastTarget = false,
            });
        }
        // a LayoutGroup that also carries a graphic gets a full-rect background
        // child so the container keeps its visual without blocking layout
        if ((n.IsVLayout || n.IsHLayout) && (n.HasImage || n.HasRawImage))
        {
            ordered.Insert(0, new UINode
            {
                Name = "_Background",
                HasImage = n.HasImage,
                HasRawImage = n.HasRawImage && !n.HasImage,
                ImageSprite = n.ImageSprite,
                RawTexture = n.RawTexture,
                ImgType = n.ImgType,
                SpriteBorder = n.SpriteBorder,
                ImgColor = n.ImgColor,
                Rect = n.Rect,
                ParentRectForEmit = n.Rect,
                ForceFullRect = true,
                RaycastTarget = false,
            });
            n.HasImage = false;   // background emitted; container itself is pure
            n.HasRawImage = false;
        }
        ordered.AddRange(n.Children);

        bool parentIsContainer = n.IsVLayout || n.IsHLayout;
        foreach (var c in ordered)
        {
            // Container children are laid out by the container at runtime -
            // baked anchor/offset blocks are stale and only fight the layout.
            if (parentIsContainer)
            {
                c.AnchorBlock = "layout_mode = 2\n";
                if (n.ChildControlWidth)
                    c.AnchorBlock += $"size_flags_horizontal = {(n.ChildForceExpandWidth ? 15 : 3)}\n";
                if (n.ChildControlHeight)
                    c.AnchorBlock += $"size_flags_vertical = {(n.ChildForceExpandHeight ? 15 : 3)}\n";
            }
            else
            {
                c.AnchorBlock = BuildAnchorBlock(c);
            }
            EmitNode(c, parentPath == "." ? name : $"{parentPath}/{name}", em, underButton);
        }
    }

    // ================= Texture export (sprite -> PNG, MD5-10 dedup) =================

    static string GetTextureResId(UINode n, Emitter em)
    {
        var ctx = em.Ctx;
        byte[] png = null;
        string baseName = "texture";
        long keyPathID = 0;

        if (n.HasImage && n.ImageSprite != null)
        {
            keyPathID = n.ImageSprite.m_PathID;
            if (em.SpriteResId.TryGetValue(keyPathID, out var cached)) return cached;
            try { png = n.ImageSprite.GetPngBytes(); } catch { png = null; }
            baseName = SanitizeName(n.ImageSprite.m_Name);
        }
        else if (n.HasRawImage && n.RawTexture != null)
        {
            keyPathID = n.RawTexture.m_PathID;
            try { png = SpriteHelper.GetTexturePngBytes(n.RawTexture); } catch { png = null; }
            baseName = SanitizeName(n.RawTexture.m_Name ?? "texture");
        }

        if (png == null) return null;

        var hash = Convert.ToHexString(MD5.HashData(png)).ToLowerInvariant();
        var h10 = hash.Substring(0, 10);

        if (!ctx.HashToPath.TryGetValue(h10, out var resPath))
        {
            var file = $"{baseName}.{h10}.png";
            File.WriteAllBytes(Path.Combine(ctx.TexDir, file), png);
            resPath = $"{ctx.ResPrefix}/textures/{file}";
            ctx.HashToPath[h10] = resPath;
            ctx.TexturesWritten++;
        }
        else
        {
            ctx.TexturesDeduped++;
        }

        // per-tscn ext resource dedup by content hash
        if (!em.HashToResId.TryGetValue(h10, out var id))
        {
            id = em.AddTexture(resPath);
            em.HashToResId[h10] = id;
        }
        if (keyPathID != 0) em.SpriteResId[keyPathID] = id;
        return id;
    }

    // ================= Root export =================

    static void ExportRoot(GameObject rootGo, List<GameObject> canvasGOs, Ctx ctx)
    {
        var em = new Emitter { Ctx = ctx };
        var sb = em.Sb;
        var rootName = SanitizeName(rootGo.m_Name);

        // top-level canvases: not a descendant of another canvas in this group
        var canvasGoIds = canvasGOs.Select(c => c.m_PathID).ToHashSet();
        var topLevel = new List<GameObject>();
        foreach (var cgo in canvasGOs)
        {
            bool nested = false;
            var t = GetTransform(cgo);
            int guard = 0;
            while (t != null && guard++ < 64)
            {
                if (!t.m_Father.TryGet(out var ft)) break;
                GameObject fgo;
                if (!ft.m_GameObject.TryGet(out fgo)) break;
                if (canvasGoIds.Contains(fgo.m_PathID)) { nested = true; break; }
                t = GetTransform(fgo);
            }
            if (!nested) topLevel.Add(cgo);
        }

        // Bundles carry the same logical canvas serialized in several packed
        // files (scene + its prefab/additive copies), so one group can list the
        // same canvas ×N. Keep one layer per distinct hierarchy path (first
        // wins) — the duplicates emitted ×2/×5 copies of every canvas.
        var seenCanvasPaths = new HashSet<string>(StringComparer.Ordinal);
        topLevel = topLevel.Where(cgo => seenCanvasPaths.Add(HierarchyPath(cgo))).ToList();

        ctx.Canvases += topLevel.Count;

        sb.AppendLine($"[node name=\"{rootName}\" type=\"Node\"]");
        sb.AppendLine();

        // NOTE: parent paths must NOT include the root node's own name — Godot
        // resolves node paths against the root's CHILDREN (SceneExporter output
        // uses the same convention). With the root name in every path, large
        // parts of the canvas silently fail to attach ("has vanished" warnings)
        // and the tree flattens.
        var layerNames = new HashSet<string>();
        foreach (var cgo in topLevel)
        {
            string layerName = SanitizeName(cgo.m_Name);
            for (int i = 2; !layerNames.Add(layerName); i++) layerName = SanitizeName(cgo.m_Name) + "_" + i;

            sb.AppendLine($"[node name=\"{layerName}\" type=\"CanvasLayer\" parent=\".\"]");
            sb.AppendLine();

            var visited = new HashSet<long>();
            var cn = BuildNode(cgo, ctx, visited);
            if (cn == null) continue;

            // canvas root is full-rect at design resolution
            var designRect = new RectF { X = 0, Y = 0, W = ctx.DesignW, H = ctx.DesignH };
            cn.Rect = designRect;
            cn.ParentRectForEmit = designRect;
            cn.ForceFullRect = true;
            foreach (var c in cn.Children) ComputeRects(c, cn.Rect);

            cn.AnchorBlock = BuildAnchorBlock(cn);
            EmitNode(cn, layerName, em, false);
        }

        // assemble: header + ext resources + body
        var final = new StringBuilder();
        final.AppendLine($"[gd_scene load_steps={em.ExtTextures.Count + 1}]");
        foreach (var (id, path) in em.ExtTextures)
            final.AppendLine($"[ext_resource type=\"Texture2D\" path=\"{path}\" id=\"{id}\"]");
        if (em.ExtTextures.Count > 0) final.AppendLine();
        final.Append(sb.ToString());

        // unique file name across all roots (many scenes share generic names like "Canvas")
        string fileName = rootName;
        for (int i = 2; !ctx.UsedFileNames.Add(fileName); i++) fileName = $"{rootName}_{i}";

        var outPath = Path.Combine(ctx.OutDir, $"{fileName}.tscn");
        File.WriteAllText(outPath, final.ToString());
        ctx.Roots++;
        Console.WriteLine($"  OK {fileName}: {topLevel.Count} canvas layer(s) -> {outPath}");
    }

    // ================= Entry point =================

    public static void Run(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("Usage: TestCLI --export-ui <outDir> [--design W H] [--res PREFIX] <bundle...>");
            return;
        }

        var ctx = new Ctx();
        var bundles = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--design" && i + 2 < args.Length)
            {
                ctx.DesignW = int.Parse(args[++i]);
                ctx.DesignH = int.Parse(args[++i]);
            }
            else if (args[i] == "--res" && i + 1 < args.Length)
            {
                ctx.ResPrefix = args[++i].TrimEnd('/');
            }
            else bundles.Add(args[i]);
        }

        ctx.OutDir = Path.GetFullPath(bundles[0]);
        ctx.TexDir = Path.Combine(ctx.OutDir, "textures");
        if (ctx.ResPrefix == null) ctx.ResPrefix = "res://" + Path.GetFileName(ctx.OutDir);
        Directory.CreateDirectory(ctx.TexDir);

        // pre-scan existing texture catalog for MD5-10 dedup
        foreach (var existing in Directory.EnumerateFiles(ctx.TexDir, "*.png"))
        {
            var fn = Path.GetFileName(existing);
            var dot = fn.LastIndexOf('.');
            if (dot < 0) continue;
            var stem = fn.Substring(0, dot);
            var lastDot = stem.LastIndexOf('.');
            if (lastDot < 0) continue;
            var h10 = stem.Substring(lastDot + 1);
            if (h10.Length == 10)
                ctx.HashToPath.TryAdd(h10, $"{ctx.ResPrefix}/textures/{fn}");
        }

        Console.WriteLine($"[ui] design resolution: {ctx.DesignW}x{ctx.DesignH}, out: {ctx.OutDir}");

        var am = new AssetsManager();
        foreach (var p in bundles.Skip(1))
        {
            if (!File.Exists(p)) { Console.WriteLine($"[warn] missing: {p}"); continue; }
            try { am.LoadFiles(p); Console.WriteLine($"loaded: {Path.GetFileName(p)}"); }
            catch (Exception e) { Console.WriteLine($"[error] {Path.GetFileName(p)}: {e.Message}"); }
        }

        // find all Canvas objects (classID 223 — untyped in AssetStudio)
        var canvasObjs = new List<ASObj>();
        foreach (var f in am.assetsFileList)
            foreach (var o in f.Objects)
                if (o.serializedType != null && (int)o.serializedType.classID == 223)
                    canvasObjs.Add(o);

        Console.WriteLine($"[ui] canvases found: {canvasObjs.Count}");
        if (canvasObjs.Count == 0)
        {
            // Loader-health probe: what did we actually read?
            foreach (var f in am.assetsFileList)
            {
                int typed = 0, objects = f.Objects?.Count ?? 0;
                foreach (var o in f.Objects)
                    if (o.serializedType != null) typed++;
                Console.WriteLine($"[ui][probe] file={f.fileName} objects={objects} typed={typed}");
            }
            if (am.assetsFileList.Count == 0)
                Console.WriteLine("[ui][probe] NO assets files loaded at all");
        }
        else
        {
            // m_IsActive probe: first few canvases' root GOs — raw field vs typetree.
            int probed = 0;
            foreach (var co in canvasObjs)
            {
                if (probed++ >= 4) break;
                var f = SafeToType(co);
                var goRef = PPtrId(f, "m_GameObject");
                if (goRef == null) continue;
                var goObj = ResolvePPtr(co.assetsFile, goRef.Value.fileID, goRef.Value.pathID);
                if (!(goObj is GameObject g)) continue;
                var dict = SafeToType(g);
                string keys = dict == null ? "<null dict>" : string.Join(",", dict.Keys.Cast<string>().Take(12));
                object ttActive = dict != null && dict.Contains("m_IsActive") ? dict["m_IsActive"] : null;
                Console.WriteLine($"[ui][probe] go='{g.m_Name}' tt.m_IsActive={ttActive?.ToString() ?? "<absent>"} keys=[{keys}]");
            }
        }

        // group by topmost ancestor GO (reference-keyed: avoids cross-file pathID collisions)
        var groups = new Dictionary<GameObject, List<GameObject>>();
        foreach (var co in canvasObjs)
        {
            var f = SafeToType(co);
            var goRef = PPtrId(f, "m_GameObject");
            if (goRef == null) continue;
            var goObj = ResolvePPtr(co.assetsFile, goRef.Value.fileID, goRef.Value.pathID);
            if (!(goObj is GameObject cgo)) continue;

            var root = cgo;
            int guard = 0;
            while (guard++ < 64)
            {
                var t = GetTransform(root);
                if (t == null || t.m_Father == null) break;
                GameObject fgo;
                if (!t.m_Father.TryGet(out fgo)) break;
                root = fgo;
            }

            if (!groups.TryGetValue(root, out var list))
                groups[root] = list = new List<GameObject>();
            list.Add(cgo);
        }

        int exported = 0;
        foreach (var kv in groups)
        {
            try
            {
                ExportRoot(kv.Key, kv.Value, ctx);
                exported++;
            }
            catch (Exception e)
            {
                Console.WriteLine($"  FAIL root '{kv.Key.m_Name}': {e.GetType().Name} {e.Message}");
            }
        }

        Console.WriteLine($"\n=== UI export complete ===");
        Console.WriteLine($"  roots: {exported}, canvas layers: {ctx.Canvases}, nodes: {ctx.NodesExported}");
        Console.WriteLine($"  textures: {ctx.TexturesWritten} written, {ctx.TexturesDeduped} deduped -> {ctx.TexDir}");
    }
}
