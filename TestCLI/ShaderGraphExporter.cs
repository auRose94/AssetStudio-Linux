using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

/// <summary>
/// Converts Unity ShaderGraph assets (.shadergraph / .shadersubgraph) into Godot 4.7
/// VisualShader resources (.tres) that load and edit in Godot's visual shader editor.
///
/// Two Unity serialized forms are handled:
///   * modern "GraphData" MultiJson (Unity 2022.x — concatenated JSON docs, one per object)
///   * legacy "SerializableGuid" form (2021-era; m_SerializableNodes with stringified
///     JSONnodeData blobs, GUID-based identity — used by the VFX-sample subgraphs)
///
/// Unity properties become uniforms (*Parameter nodes). Math/branch/UV/time/texture nodes map
/// onto Godot's native nodes. The remainder (GradientNoise, Voronoi, UV rotation, custom
/// functions, SubGraphNodes, unknown types) becomes Godot Expression nodes — with shared GLSL
/// functions emitted once per graph as a GlobalExpression node, and legacy subgraph outputs
/// mapped onto the closest fragment ports. Unfaithful ports are recorded per graph in
/// GraphResult — never dropped silently.
///
/// The .tres targets the serialization read by modules/visual_shader/visual_shader.cpp in Godot
/// 4.7.2 — node id 0 is the per-stage output node; connections are flat (from, outPort, to,
/// inPort) tuples under nodes/&lt;stage&gt;/connections. See Program.cs --convert-shadergraphs.
/// </summary>
static class ShaderGraphExporter
{
    // Godot PortType values (modules/visual_shader/visual_shader.h).
    const int PTScalar = 0, PTInt = 1, PTUint = 2, PTVec2 = 3, PTVec3 = 4, PTVec4 = 5, PTBool = 6, PTTransform = 7;

    // Godot spatial output-node input ports by Unity context-block name (from the 4.7 source).
    static readonly Dictionary<string, int> FragmentBlockPorts = new(StringComparer.Ordinal)
    {
        ["SurfaceDescription.BaseColor"] = 0,
        ["SurfaceDescription.Alpha"] = 1,
        ["SurfaceDescription.Metallic"] = 2,
        ["SurfaceDescription.Smoothness"] = 3,
        ["SurfaceDescription.Specular"] = 4,
        ["SurfaceDescription.Emission"] = 5,
        ["SurfaceDescription.Occlusion"] = 6,
        ["SurfaceDescription.NormalTS"] = 8,
        ["SurfaceDescription.AlphaClipThreshold"] = 19,
    };

    static readonly Dictionary<string, int> VertexBlockPorts = new(StringComparer.Ordinal)
    {
        ["VertexDescription.Position"] = 0,
        ["VertexDescription.Normal"] = 1,
        ["VertexDescription.Tangent"] = 2,
    };

    // Legacy SubGraphOutputNode slot names -> the SurfaceDescription names they map to.
    static readonly Dictionary<string, string> LegacyOutAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Color"] = "SurfaceDescription.BaseColor",
        ["Base Color"] = "SurfaceDescription.BaseColor",
        ["OutVector3"] = "SurfaceDescription.BaseColor",
        ["OutVector4"] = "SurfaceDescription.BaseColor",
        ["RGB"] = "SurfaceDescription.BaseColor",
        ["Opacity"] = "SurfaceDescription.Alpha",
        ["Alpha"] = "SurfaceDescription.Alpha",
        ["Metallic"] = "SurfaceDescription.Metallic",
        ["Smoothness"] = "SurfaceDescription.Smoothness",
        ["Emission"] = "SurfaceDescription.Emission",
    };

    // ---------------------------------------------------------------- results

    public class GraphResult
    {
        public string SourceFile;
        public string Name;
        public string OutFile;
        public int NodesConverted;
        public int NodesStubbed;
        public int NodesDuplicated;
        public int EdgesConverted;
        public int BlocksMapped;
        public int BlocksUnsupported;
        public string UnityTarget;
        public List<string> Notes = new();
        public string Error;
    }

    // ---------------------------------------------------------------- parsed Unity model

    sealed class SlotInfo
    {
        public int Index;             // position in the node's slot array (== Unity's m_SlotId)
        public string TName;
        public bool IsOutput;
        public string Name;
        public JsonElement Doc;
    }

    sealed class NodeInfo
    {
        public string Id;
        public string TName;
        public string Short => TName is null ? "Unknown" : TName[(TName.LastIndexOf('.') + 1)..];
        public string Title = "";
        public float X, Y;
        public SlotInfo[] Slots = Array.Empty<SlotInfo>();
        public JsonElement Doc = default;
        public NodeInfo PropDef;      // PropertyNode -> property definition node
    }

    sealed class EdgeInfo
    {
        public NodeInfo From;
        public int FromSlot;
        public NodeInfo To;
        public int ToSlot;
    }

    sealed class GraphInfo
    {
        public string Path = "";
        public bool Modern;
        public List<NodeInfo> Nodes = new();
        public List<NodeInfo> Props = new();
        public List<EdgeInfo> Edges = new();
        public List<NodeInfo> VertexBlocks = new();
        public List<NodeInfo> FragmentBlocks = new();
    }

    // ---------------------------------------------------------------- Godot emission model

    sealed class GNode
    {
        public int Id;
        public string Type;
        public readonly List<(string name, string value)> Props = new();
        public float X = 100, Y = 100;
        public bool Stub;

        public void P(string name, string value) => Props.Add((name, value));
    }

    sealed class Stage
    {
        public string Name;
        public readonly List<GNode> Nodes = new();
        public readonly List<int[]> Connections = new();
        // Godot 4.7 reserves ids 0 (the output node) and 1 — add_node rejects anything smaller.
        public int NextId = 2;
        public int GlobalFnsNext;
        public readonly Dictionary<string, (int id, int port)> Ports = new();
        public readonly Dictionary<string, Func<(int id, int port)>> Factories = new();
        public readonly List<string> Notes = new();
        public int BlocksMapped;
        public int BlocksUnsupported;

        public GNode Add(GNode gn)
        {
            gn.Id = NextId++;
            Nodes.Add(gn);
            return gn;
        }

        public void Connect(int from, int fromPort, int to, int toPort) =>
            Connections.Add(new[] { from, fromPort, to, toPort });

        public (int id, int port) ResolvePort(NodeInfo n, int slot)
        {
            if (Ports.TryGetValue(n.Id + ":" + slot, out var addr)) return addr;
            if (Factories.TryGetValue(n.Id + ":" + slot, out var factory)) return factory();
            return (-1, 0);
        }

        public void Register(NodeInfo n, int slot, int id, int port) => Ports[n.Id + ":" + slot] = (id, port);

        public void RegisterFactory(NodeInfo n, int slot, Func<(int id, int port)> f) =>
            Factories[n.Id + ":" + slot] = f;
    }

    sealed class InputMap
    {
        readonly Dictionary<string, (int id, int port)> map = new();
        public void Set(NodeInfo n, int slot, int id, int port) => map[n.Id + ":" + slot] = (id, port);
        public bool TryGet(NodeInfo n, int slot, out (int id, int port) v) => map.TryGetValue(n.Id + ":" + slot, out v);
    }

    /// <summary>Which graph's edges a conversion consults (the parent graph's).</summary>
    sealed class EdgeCtx
    {
        public readonly GraphInfo Graph;
        public readonly Dictionary<string, List<EdgeInfo>> EdgesInto;

        public EdgeCtx(GraphInfo g)
        {
            Graph = g;
            EdgesInto = g.Edges
                .Where(e => e?.To?.Id != null && e.From != null)
                .GroupBy(e => e.To.Id)
                .ToDictionary(k => k.Key, k => k.ToList(), StringComparer.Ordinal);
        }

        public EdgeInfo Feeder(NodeInfo n, int slot) =>
            EdgesInto.TryGetValue(n.Id, out var list) ? list.LastOrDefault(e => e.ToSlot == slot) : null;

        public bool IsWired(NodeInfo n, int slot) => Feeder(n, slot) != null;
    }

    /// <summary>Shared per-root conversion state (uniform dedup + shared GLSL emission).</summary>
    sealed class GraphState
    {
        public readonly HashSet<string> UniformNames = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> GlobalFns = new(StringComparer.Ordinal);

        public string UniqueUniform(string name)
        {
            var base0 = SanitizeUniform(name);
            if (base0.Length == 0) base0 = "unnamed";
            if (UniformNames.Add(base0)) return base0;
            for (int i = 2; ; i++)
            {
                var cand = base0 + "_" + i;
                if (UniformNames.Add(cand)) return cand;
            }
        }
    }

    // ---------------------------------------------------------------- public API

    public static List<GraphResult> ConvertAll(string sourceDir, string outDir)
    {
        var results = new List<GraphResult>();
        if (!Directory.Exists(sourceDir)) return results;
        Directory.CreateDirectory(outDir);

        var files = Directory
            .EnumerateFiles(sourceDir, "*.shadergraph", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(sourceDir, "*.shadersubgraph", SearchOption.AllDirectories))
            .ToList();
        if (files.Count == 0) return results;

        var guidToFile = BuildGuidIndex(sourceDir);
        foreach (var file in files)
        {
            var result = new GraphResult
            {
                SourceFile = Path.GetRelativePath(sourceDir, file),
                Name = Path.GetFileNameWithoutExtension(file),
            };
            results.Add(result);
            try
            {
                var graph = ParseGraph(file);
                ConvertRoot(graph, outDir, result);
                Console.WriteLine($"  [shadergraph] {result.Name} -> {result.OutFile} " +
                    $"({result.NodesConverted} nodes, {result.NodesStubbed} stubbed, " +
                    $"{result.EdgesConverted} wires, {result.BlocksMapped} blocks mapped)");
            }
            catch (Exception e)
            {
                // The manifest keeps the full stack so one-line FAIL entries stay greppable while
                // still carrying the fix's location.
                result.Error = $"{e.GetType().Name}: {e.Message}";
                Console.WriteLine($"  [shadergraph] FAIL {result.Name}: {e.GetType().Name}: {e.Message}");
                if (e.StackTrace != null)
                {
                    var frame = e.StackTrace.Split('\n').Skip(1).FirstOrDefault(l => l.Contains("ShaderGraphExporter"))
                        ?? e.StackTrace.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "";
                    Console.WriteLine($"      at {frame.Trim()}");
                }
            }
        }
        return results;
    }

    static void ConvertRoot(GraphInfo g, string outDir, GraphResult result)
    {
        var frag = new Stage { Name = "fragment" };
        var vtx = new Stage { Name = "vertex" };
        var state = new GraphState();

        var deps = EdgesByInput(g);
        var fragSet = ReachableSet(g.FragmentBlocks, deps);
        var vtxSet = ReachableSet(g.VertexBlocks, deps);

        foreach (var n in g.Nodes.Where(n => !fragSet.Contains(n) && !vtxSet.Contains(n) && n.Short != "BlockNode"))
        {
            fragSet.Add(n);
            result.Notes.Add($"'{NodeTitle(n)}' ({n.Short}) is unconnected; placed in the fragment stage");
        }
        result.NodesDuplicated = fragSet.Count(n => vtxSet.Contains(n));

        BuildStage(g, state, frag, "fragment", FragmentBlockPorts, g.FragmentBlocks, fragSet);
        BuildStage(g, state, vtx, "vertex", VertexBlockPorts, g.VertexBlocks, vtxSet);
        if (vtx.Connections.Count == 0 && vtxSet.Count > 0)
            result.Notes.Add("vertex stage has nodes but nothing reaches the output; kept for reference");

        // Shared GLSL functions: one GlobalExpression node each, placed in the fragment stage
        // when it has content (Godot's global code is shared by both stages), else in vertex.
        int fnRow = 0;
        foreach (var fn in state.GlobalFns)
        {
            var holder = frag.Nodes.Count > 0 || vtx.Nodes.Count == 0 ? frag : vtx;
            var gn = holder.Add(new GNode { X = -660, Y = -240 - 150 * fnRow });
            gn.Type = "VisualShaderNodeGlobalExpression";
            gn.P("expression", Quote(fn.Value));
            gn.P("size", "Vector2(560, 130)");
            fnRow++;
        }

        result.NodesConverted = frag.Nodes.Count + vtx.Nodes.Count;
        result.NodesStubbed = frag.Nodes.Count(x => x.Stub) + vtx.Nodes.Count(x => x.Stub);
        result.EdgesConverted = frag.Connections.Count + vtx.Connections.Count;
        result.BlocksMapped = frag.BlocksMapped + vtx.BlocksMapped;
        result.BlocksUnsupported = frag.BlocksUnsupported + vtx.BlocksUnsupported;
        result.Notes.AddRange(frag.Notes.Concat(vtx.Notes));

        var outName = SafeName(result.Name) + ".tres";
        File.WriteAllText(Path.Combine(outDir, outName), EmitTres(vtx, frag));
        result.OutFile = outName;
    }

    // ---------------------------------------------------------------- stage build

    static void BuildStage(GraphInfo g, GraphState state, Stage st, string stageName,
        Dictionary<string, int> blockPorts, List<NodeInfo> ctxBlocks, HashSet<NodeInfo> set)
    {
        st.Name = stageName;
        var ctx = new EdgeCtx(g);
        var inputMap = new InputMap();

        // Phase A — convert every in-stage node, registering output ports + input destinations.
        foreach (var n in TopoOrder(set))
        {
            if (n.Short is "BlockNode" or "SubGraphOutputNode") continue;
            if (n.Short == "PreviewNode") { st.Notes.Add("skipped Unity Preview node (display only)"); continue; }
            if (n.Short == "PropertyNode") n.PropDef = ResolveProperty(g, n, st.Notes);
            try
            {
                ConvertNode(st, n, inputMap, ctx, state);
            }
            catch (Exception e)
            {
                st.Notes.Add($"conversion failed for '{NodeTitle(n)}' ({n.Short}): {e.Message}");
            }
        }

        // Phase B — wire every edge whose destination is in this stage.
        foreach (var e in g.Edges)
        {
            if (e.From == null || e.To == null) continue;
            if (!set.Contains(e.To) || !set.Contains(e.From)) continue;

            if (e.To.Short == "BlockNode")
            {
                WireBlock(st, e, blockPorts, stageName);
                continue;
            }

            var src = st.ResolvePort(e.From, e.FromSlot);
            if (src.id <= 0)
            {
                st.Notes.Add($"edge into '{NodeTitle(e.To)}':{e.ToSlot} — unconverted source, dropped");
                continue;
            }
            if (!inputMap.TryGet(e.To, e.ToSlot, out var dst))
            {
                st.Notes.Add($"edge into '{NodeTitle(e.To)}' port '{SlotTitle(e.To, e.ToSlot)}' — no Godot input port, dropped");
                continue;
            }
            st.Connect(src.id, src.port, dst.id, dst.port);
        }
    }

    static string NodeTitle(NodeInfo n) => n.Title is { Length: > 0 } t ? t : n.Short;
    static string SlotTitle(NodeInfo n, int slot) =>
        n.Slots.FirstOrDefault(s => s.Index == slot)?.Name ?? slot.ToString();

    static Dictionary<string, List<(NodeInfo from, int slot)>> EdgesByInput(GraphInfo g)
    {
        var d = new Dictionary<string, List<(NodeInfo from, int slot)>>(StringComparer.Ordinal);
        foreach (var e in g.Edges)
        {
            if (e.From == null || e.To == null) continue;
            if (!d.TryGetValue(e.To.Id, out var lst)) d[e.To.Id] = lst = new();
            lst.Add((e.From, e.FromSlot));
        }
        return d;
    }

    static HashSet<NodeInfo> ReachableSet(List<NodeInfo> blocks,
        Dictionary<string, List<(NodeInfo from, int slot)>> dependents)
    {
        var set = new HashSet<NodeInfo>();
        foreach (var b in blocks) Walk(b);
        void Walk(NodeInfo n)
        {
            if (n == null || !set.Add(n)) return;
            if (dependents.TryGetValue(n.Id, out var lst))
                foreach (var (from, _) in lst) Walk(from);
        }
        return set;
    }

    static List<NodeInfo> TopoOrder(HashSet<NodeInfo> set) =>
        set.OrderBy(n => float.IsNaN(n.X) ? 1e6f : -n.X)
           .ThenBy(n => n.Id, StringComparer.Ordinal)
           .ToList();

    static NodeInfo ResolveProperty(GraphInfo g, NodeInfo n, List<string> notes)
    {
        string pid = null;
        try { pid = n.Doc.GetProperty("m_Property").GetProperty("m_Id").GetString(); }
        catch
        {
            try { pid = n.Doc.GetProperty("m_PropertyGuidSerialized").GetString(); }
            catch { }
        }
        if (pid == null)
        {
            notes.Add($"property node '{NodeTitle(n)}' has an unreadable property reference");
            return null;
        }
        var def = g.Props.FirstOrDefault(p => string.Equals(p.Id, pid, StringComparison.OrdinalIgnoreCase));
        if (def == null) notes.Add($"property node '{NodeTitle(n)}' references a missing property ({pid})");
        return def;
    }

    // ---------------------------------------------------------------- node conversions

    static void ConvertNode(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx, GraphState state)
    {
        switch (n.Short)
        {
            case "PropertyNode": ConvertProperty(st, n, state); break;
            case "MultiplyNode": ConvertOp2(st, n, inputMap, ctx, 2, 2); break;
            case "AddNode": ConvertOp2(st, n, inputMap, ctx, 0, 0); break;
            case "SubtractNode": ConvertOp2(st, n, inputMap, ctx, 1, 1); break;
            case "DivideNode": ConvertOp2(st, n, inputMap, ctx, 3, 3); break;
            case "MaximumNode": ConvertOp2(st, n, inputMap, ctx, 6, 6); break;
            case "MinimumNode": ConvertOp2(st, n, inputMap, ctx, 7, 7); break;
            case "SaturateNode": ConvertUnary(st, n, inputMap, ctx, 18, 1); break;
            case "OneMinusNode": ConvertUnary(st, n, inputMap, ctx, 31, 32); break;
            case "NegateNode": ConvertUnary(st, n, inputMap, ctx, 19, 2); break;
            case "SignNode": ConvertUnary(st, n, inputMap, ctx, 13, 25); break;
            case "NormalizeNode": ConvertUnary(st, n, inputMap, ctx, -1, 0); break;
            case "AbsoluteNode": ConvertUnary(st, n, inputMap, ctx, 12, 4); break;
            case "FloorNode": ConvertUnary(st, n, inputMap, ctx, 14, 17); break;
            case "CeilingNode": ConvertUnary(st, n, inputMap, ctx, 16, 12); break;
            case "FractionNode": ConvertUnary(st, n, inputMap, ctx, 17, 19); break;
            case "SquareRootNode": ConvertUnary(st, n, inputMap, ctx, 11, 28); break;
            case "LerpNode": ConvertLerp(st, n, inputMap, ctx); break;
            case "SmoothstepNode": ConvertSmoothStep(st, n, inputMap, ctx); break;
            case "RemapNode": ConvertRemap(st, n, inputMap, ctx); break;
            case "SplitNode": ConvertSplit(st, n, inputMap, ctx); break;
            case "CombineNode": ConvertCombine(st, n, inputMap, ctx); break;
            case "Vector2Node": ConvertConstNode(st, n, inputMap, ctx, 2); break;
            case "Vector3Node": ConvertConstNode(st, n, inputMap, ctx, 3); break;
            case "Vector4Node": ConvertConstNode(st, n, inputMap, ctx, 4); break;
            case "ConstantNode": ConvertConstNode(st, n, inputMap, ctx, 1); break;
            case "TimeNode": ConvertTime(st, n, ctx); break;
            case "UVNode": ConvertUv(st, n); break;
            case "SampleTexture2DNode": ConvertSample(st, n, inputMap, ctx); break;
            case "BranchNode": ConvertBranch(st, n, inputMap, ctx); break;
            case "DistanceNode": ConvertDistance(st, n, inputMap, ctx); break;
            case "RotateNode": ConvertRotate(st, n, inputMap, ctx); break;
            case "GradientNoiseNode": ConvertNoise(st, n, inputMap, ctx, state, false); break;
            case "VoronoiNode": ConvertNoise(st, n, inputMap, ctx, state, true); break;
            case "CameraNode": ConvertCamera(st, n, inputMap, ctx); break;
            case "ScreenPositionNode":
                if (st.Name == "fragment")
                    ConvertInputNode(st, n, "screen_uv",
                        "Screen Position exported as screen_uv (Unity's space setting ignored)");
                else
                    ConvertUnknown(st, n, inputMap, ctx, "fragment-only input in the vertex stage");
                break;
            case "DepthNode":
            case "SceneDepthNode":
                if (st.Name == "fragment")
                {
                    var gd = st.Add(new GNode { Type = "VisualShaderNodeLinearSceneDepth", X = n.X, Y = n.Y + 40 });
                    st.Register(n, OutSlotIdx(n), gd.Id, 0);
                    st.Notes.Add("Scene Depth approximated with Godot's LinearSceneDepth " +
                                 "(perspective-corrected, not Unity's raw 0-1 depth)");
                }
                else ConvertUnknown(st, n, inputMap, ctx, "fragment-only input in the vertex stage");
                break;
            case "PositionNode": ConvertPosition(st, n, inputMap, ctx); break;
            case "NormalVectorNode":
            case "NormalNode": ConvertInputNode(st, n, "normal", null); break;
            case "TangentVectorNode":
            case "TangentNode": ConvertInputNode(st, n, "tangent", null); break;
            case "BitangentVectorNode": ConvertInputNode(st, n, "binormal", null); break;
            case "TransformationMatrixNode": ConvertTransformMatrix(st, n); break;
            case "SubGraphNode":
                ConvertSubGraphNode(st, n, inputMap, ctx);
                break;
            case "CustomFunctionNode": ConvertCustomFunction(st, n, inputMap, ctx); break;
            default: ConvertUnknown(st, n, inputMap, ctx, null); break;
        }
    }

    // ---- property (uniform) nodes ---------------------------------------------------------

    static void ConvertProperty(Stage st, NodeInfo n, GraphState state)
    {
        var def = n.PropDef;
        if (def == null)
        {
            var stub = st.Add(new GNode { Type = "VisualShaderNodeFloatConstant", X = n.X, Y = n.Y + 40, Stub = true });
            stub.P("constant", "0");
            st.Register(n, 0, stub.Id, 0);
            st.Notes.Add($"Property '{NodeTitle(n)}': definition missing — exported as constant 0");
            return;
        }
        var raw = def.Doc;
        var typeName = def.TName[(def.TName.LastIndexOf('.') + 1)..];
        var propName = state.UniqueUniform(GetStr(raw, "m_Name") ?? "unnamed");
        GNode gn = null;
        switch (typeName)
        {
            case "Vector1ShaderProperty":
                gn = UniformNode("VisualShaderNodeFloatParameter", n, propName);
                gn.P("default_value_enabled", "true");
                gn.P("default_value", F(GetNum(raw, "m_Value")));
                break;
            case "Vector2ShaderProperty":
                gn = UniformNode("VisualShaderNodeVec2Parameter", n, propName);
                gn.P("default_value_enabled", "true");
                gn.P("default_value", VecLiteral(raw, "m_Value", 2));
                break;
            case "Vector3ShaderProperty":
                gn = UniformNode("VisualShaderNodeVec3Parameter", n, propName);
                gn.P("default_value_enabled", "true");
                gn.P("default_value", VecLiteral(raw, "m_Value", 3));
                break;
            case "Vector4ShaderProperty":
                gn = UniformNode("VisualShaderNodeVec4Parameter", n, propName);
                gn.P("default_value_enabled", "true");
                gn.P("default_value", VecLiteral(raw, "m_Value", 4));
                break;
            case "ColorShaderProperty":
                gn = UniformNode("VisualShaderNodeColorParameter", n, propName);
                gn.P("default_value_enabled", "true");
                gn.P("default_value", ColorLiteral(raw, "m_Value"));
                break;
            case "BooleanShaderProperty":
                gn = UniformNode("VisualShaderNodeBooleanParameter", n, propName);
                gn.P("default_value_enabled", "true");
                gn.P("default_value", GetBool(raw, "m_Value") ? "true" : "false");
                break;
            case "Texture2DShaderProperty":
                gn = UniformNode("VisualShaderNodeTexture2DParameter", n, propName);
                break;
            default:
            {
                var fallback = st.Add(new GNode
                {
                    Type = "VisualShaderNodeFloatConstant", X = n.X, Y = n.Y + 40, Stub = true,
                });
                fallback.P("constant", "0");
                st.Register(n, 0, fallback.Id, 0);
                st.Notes.Add($"property '{GetStr(raw, "m_Name")}' ({typeName}) has no Godot uniform — exported as 0");
                return;
            }
        }
        st.Add(gn);
        st.Register(n, 0, gn.Id, 0);
    }

    static GNode UniformNode(string type, NodeInfo n, string propName)
    {
        var gn = new GNode { Type = type, X = n.X, Y = n.Y + 40 };
        gn.P("parameter_name", Quote(propName));
        return gn;
    }

    // ---- arithmetic -----------------------------------------------------------------------

    static void ConvertOp2(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx, int floatOp, int vectorOp)
    {
        // Unity: A(0), B(1) inputs, Out(2). Godot FloatOp/VectorOp: a(0), b(1), out(0).
        var outType = OutType(n);
        GNode gn = outType == PTScalar
            ? new GNode { Type = "VisualShaderNodeFloatOp", X = n.X, Y = n.Y + 40 }
            : new GNode { Type = "VisualShaderNodeVectorOp", X = n.X, Y = n.Y + 40 };
        if (outType == PTScalar)
            gn.P("operator", floatOp.ToString());
        else
        {
            gn.P("op_type", OpTypeOf(outType).ToString());
            gn.P("operator", vectorOp.ToString());
        }
        st.Add(gn);
        st.Register(n, 2, gn.Id, 0);
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
        MapInput(st, n, 1, gn.Id, 1, inputMap, ctx);
    }

    static void ConvertUnary(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx, int floatFunc, int vectorFunc)
    {
        var outType = OutType(n);
        GNode gn = outType == PTScalar
            ? new GNode { Type = "VisualShaderNodeFloatFunc", X = n.X, Y = n.Y + 40 }
            : new GNode { Type = "VisualShaderNodeVectorFunc", X = n.X, Y = n.Y + 40 };
        if (floatFunc >= 0)
            gn.P("function", (outType == PTScalar ? floatFunc : vectorFunc).ToString());
        if (outType != PTScalar)
            gn.P("op_type", OpTypeOf(outType).ToString());
        st.Add(gn);
        st.Register(n, 1, gn.Id, 0);
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
    }

    static void ConvertLerp(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity: A(0), B(1), T(2), Out(3) -> Godot Mix: a(0), b(1), weight(2).
        var aType = PortTypeOfSlot(SlotAt(n, 0));
        var tType = PortTypeOfSlot(SlotAt(n, 2));
        int opType = aType switch
        {
            PTScalar => 0,
            PTVec2 => tType == PTVec2 ? 1 : 2,
            PTVec3 => tType == PTVec3 ? 3 : 4,
            PTVec4 => tType == PTVec4 ? 5 : 6,
            _ => 0,
        };
        var gn = new GNode { Type = "VisualShaderNodeMix", X = n.X, Y = n.Y + 40 };
        gn.P("op_type", opType.ToString());
        st.Add(gn);
        st.Register(n, 3, gn.Id, 0);
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
        MapInput(st, n, 1, gn.Id, 1, inputMap, ctx);
        MapInput(st, n, 2, gn.Id, 2, inputMap, ctx);
    }

    static void ConvertSmoothStep(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity: Edge1(0), Edge2(1), In(2), Out(3) -> Godot SmoothStep: edge0(0), edge1(1), x(2).
        var inType = PortTypeOfSlot(SlotAt(n, 2));
        var eType = PortTypeOfSlot(SlotAt(n, 0));
        int opType = inType switch
        {
            PTScalar => 0,
            PTVec2 => eType == PTVec2 ? 1 : 2,
            PTVec3 => eType == PTVec3 ? 3 : 4,
            PTVec4 => eType == PTVec4 ? 5 : 6,
            _ => 0,
        };
        var gn = new GNode { Type = "VisualShaderNodeSmoothStep", X = n.X, Y = n.Y + 40 };
        gn.P("op_type", opType.ToString());
        st.Add(gn);
        st.Register(n, 3, gn.Id, 0);
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
        MapInput(st, n, 1, gn.Id, 1, inputMap, ctx);
        MapInput(st, n, 2, gn.Id, 2, inputMap, ctx);
    }

    static void ConvertRemap(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity: In(0), InMinMax(1), OutMinMax(2), Out(3) -> Godot Remap: value(0),
        // input min(1), input max(2), output min(3), output max(4).
        var inType = PortTypeOfSlot(SlotAt(n, 0));
        int opType = inType switch { PTVec2 => 1, PTVec3 => 2, PTVec4 => 3, _ => 0 };
        var gn = new GNode { Type = "VisualShaderNodeRemap", X = n.X, Y = n.Y + 40 };
        gn.P("op_type", opType.ToString());
        st.Add(gn);
        st.Register(n, 3, gn.Id, 0);
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
        MapRangeSlot(st, n, 1, gn.Id, 1, inputMap, ctx);
        MapRangeSlot(st, n, 2, gn.Id, 3, inputMap, ctx);
    }

    static void MapRangeSlot(Stage st, NodeInfo n, int slotIdx, int gnId, int minPort, InputMap inputMap, EdgeCtx ctx)
    {
        var slot = SlotAt(n, slotIdx);
        if (slot == null) return;
        if (ctx.IsWired(n, slotIdx))
        {
            // Wired vec2 range: split through a decompose into the two scalar ports.
            var dec = new GNode
            {
                Type = "VisualShaderNodeVectorDecompose", X = n.X - 220, Y = n.Y + 60 * slotIdx,
            };
            dec.P("op_type", "0"); // Vector2
            st.Add(dec);
            st.Connect(dec.Id, 0, gnId, minPort);
            st.Connect(dec.Id, 1, gnId, minPort + 1);
            inputMap.Set(n, slotIdx, dec.Id, 0);
            return;
        }
        var (min, max) = SlotVec2(slot);
        var cMin = st.Add(new GNode { Type = "VisualShaderNodeFloatConstant", X = n.X - 160, Y = n.Y + 40 + 60 * slotIdx });
        cMin.P("constant", F(min));
        var cMax = st.Add(new GNode { Type = "VisualShaderNodeFloatConstant", X = n.X - 160, Y = n.Y + 90 + 60 * slotIdx });
        cMax.P("constant", F(max));
        st.Connect(cMin.Id, 0, gnId, minPort);
        st.Connect(cMax.Id, 0, gnId, minPort + 1);
    }

    static (float, float) SlotVec2(SlotInfo slot)
    {
        try
        {
            var v = slot.Doc.GetProperty("m_Value");
            return (GetNum(v, "x"), GetNum(v, "y"));
        }
        catch { return (0f, 1f); }
    }

    static void ConvertSplit(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity Split: In(0); R(1) G(2) B(3) A(4) outputs. Godot Decompose: x(0) y(1) z(2) w(3).
        var inType = PortTypeOfSlot(SlotAt(n, 0));
        var gn = new GNode { Type = "VisualShaderNodeVectorDecompose", X = n.X, Y = n.Y + 40 };
        gn.P("op_type", OpTypeOf(inType).ToString());
        st.Add(gn);
        int components = OpTypeOf(inType) switch { 0 => 2, 1 => 3, _ => 4 };
        for (int i = 1; i <= 4; i++)
        {
            if (i - 1 < components)
                st.Register(n, i, gn.Id, i - 1);
            else
                st.Notes.Add($"Split '{NodeTitle(n)}': output '{SlotTitle(n, i)}' does not exist for this vector size");
        }
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
    }

    static void ConvertCombine(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity Combine: inputs R(0) G(1) B(2) A(3); outputs RGBA(4), RGB(5), RG(6).
        // Godot's Compose node produces a single vecN; when consumers also read the RGB or RG
        // helper outputs, small Expressions are added that feed from the same component inputs.
        var outType = PortTypeOfSlot(SlotAt(n, 4));
        bool wantsRgb = GraphHasConsumer(n, 5, ctx.Graph);
        bool wantsRg = GraphHasConsumer(n, 6, ctx.Graph);

        var comp = new GNode { Type = "VisualShaderNodeVectorCompose", X = n.X, Y = n.Y + 40 };
        comp.P("op_type", OpTypeOf(outType).ToString());
        st.Add(comp);
        st.Register(n, 4, comp.Id, 0);
        int components = OpTypeOf(outType) switch { 0 => 2, 1 => 3, _ => 4 };
        for (int i = 0; i < components; i++)
            MapInput(st, n, i, comp.Id, i, inputMap, ctx);
        if (n.Slots.Any(s => s.Index >= 0 && s.Index < 4) && n.Slots.Count(s => !s.IsOutput) > components)
            st.Notes.Add($"Combine '{NodeTitle(n)}': trailing component inputs dropped (compose takes {components})");

        if (wantsRgb)
        {
            var rgbNode = new GNode { Type = "VisualShaderNodeExpression", X = n.X + 240, Y = n.Y + 40 };
            rgbNode.P("inputs", Quote("0,0,k_in0;1,0,k_in1;2,0,k_in2;"));
            rgbNode.P("outputs", Quote($"0,{PTVec3},k_out0;"));
            rgbNode.P("expression", Quote("k_out0 = vec3(k_in0, k_in1, k_in2);"));
            rgbNode.P("size", $"Vector2({F(210f)}, {F(110f)})");
            st.Add(rgbNode);
            st.Register(n, 5, rgbNode.Id, 0);
            // The component feeder edges land on Compose (registered above); Godot recomputes the
            // same values in the helper expression — so wire the helpers from the component
            // inputs by duplicating the compose's input wiring.
            var ctxFeeds = FeedsIntoCompose(st, n);
            for (int i = 0; i < 3 && i < ctxFeeds.a; i++)
                if (ctxFeeds.d[i] != null)
                    st.Connect(ctxFeeds.d[i].Id, 0, rgbNode.Id, i);
            st.Notes.Add($"Combine '{NodeTitle(n)}': RGB helper output emitted as an expression");
        }
        if (wantsRg)
        {
            var rgNode = new GNode { Type = "VisualShaderNodeExpression", X = n.X + 240, Y = n.Y + 180 };
            rgNode.P("inputs", Quote("0,0,k_in0;1,0,k_in1;"));
            rgNode.P("outputs", Quote($"0,{PTVec2},k_out0;"));
            rgNode.P("expression", Quote("k_out0 = vec2(k_in0, k_in1);"));
            rgNode.P("size", $"Vector2({F(210f)}, {F(110f)})");
            st.Add(rgNode);
            st.Register(n, 6, rgNode.Id, 0);
            var ctxFeeds = FeedsIntoCompose(st, n);
            for (int i = 0; i < 2 && i < ctxFeeds.d.Length; i++)
                if (ctxFeeds.d[i] != null)
                    st.Connect(ctxFeeds.d[i].Id, 0, rgNode.Id, i);
        }
    }

    /// <summary>
    /// Find the helper constant nodes that were created for the combine's component inputs, so
    /// the RGB/RG helpers can be fed the same values. Returns up to 4 source nodes.
    /// </summary>
    static (GNode[] d, int a) FeedsIntoCompose(Stage st, NodeInfo n)
    {
        var result = new GNode[4];
        int a = 0;
        foreach (var c in st.Connections)
        {
            // Connections into the compose node (destination id == the compose node's id) whose
            // destination port is the component index: their SOURCE is the feed to reuse.
            var compose = st.Nodes.FirstOrDefault(x => x.Id == c[2] && x.Type == "VisualShaderNodeVectorCompose");
            if (compose == null) continue;
            int port = c[3];
            if (port >= 0 && port < 4)
            {
                var src = st.Nodes.FirstOrDefault(x => x.Id == c[0]);
                if (src != null)
                {
                    result[port] = src;
                    a++;
                }
            }
        }
        return (result, a);
    }

    static bool GraphHasConsumer(NodeInfo n, int slot, GraphInfo g)
    {
        if (n == null || g == null) return false;
        foreach (var e in g.Edges)
            if (e.From == n && e.FromSlot == slot) return true;
        return false;
    }

    static void ConvertConstNode(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx, int comps)
    {
        // Unity Vector2/3/4 nodes: X(0) Y(1) [Z(2) W(3)] INPUT slots (constant when unwired),
        // Out last. ConstantNode (comps 1) has a single possibly-vector In. Godot: an Expression.
        var inSlots = n.Slots.Where(s => !s.IsOutput).ToList();
        var gn = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40 };
        var ins = new StringBuilder();
        for (int i = 0; i < inSlots.Count; i++)
            ins.Append($"{inSlots[i].Index},{PortTypeOfSlot(inSlots[i])},k_c{i};");
        int outType = comps switch { 1 => PTScalar, 2 => PTVec2, 3 => PTVec3, _ => PTVec4 };
        if (comps == 1)
        {
            // ConstantNode: In is one (typed) input feeding one typed output.
            gn.P("inputs", Quote(ins.ToString()));
            gn.P("outputs", Quote($"0,{outType},k_out;"));
            gn.P("expression", Quote("k_out = k_c0;"));
        }
        else
        {
            var args = string.Join(",", Enumerable.Range(0, comps).Select(i => "k_c" + i));
            gn.P("inputs", Quote(ins.ToString()));
            gn.P("outputs", Quote($"0,{outType},k_out;"));
            gn.P("expression", Quote($"k_out = {vecName(comps)}({args});"));
        }
        gn.P("size", $"Vector2({F(220f)}, {F(120f)})");
        st.Add(gn);
        st.Register(n, n.Slots.FirstOrDefault(s => s.IsOutput)?.Index ?? inSlots.Count, gn.Id, 0);
        for (int i = 0; i < Math.Min(inSlots.Count, comps); i++)
            MapInput(st, n, i, gn.Id, i, inputMap, ctx);
        if (comps > inSlots.Count)
            st.Notes.Add($"'{NodeTitle(n)}': {comps - inSlots.Count} trailing components default to 0");
    }

    static string vecName(int comps) => comps switch { 2 => "vec2", 3 => "vec3", _ => "vec4" };

    static int OutSlotIdx(NodeInfo n) => n.Slots.FirstOrDefault(s => s.IsOutput)?.Index ?? 0;

    static void ConvertTime(Stage st, NodeInfo n, EdgeCtx ctx)
    {
        // Unity Time: Time(0) Sine(1) Cosine(2) Delta(3) SmoothDelta(4), all scalar outputs.
        var extras = new[] { 1, 2, 3, 4 }.Where(s => UsesOutputSlot(n, s, ctx)).ToList();
        if (extras.Count == 0)
        {
            var gn = new GNode { Type = "VisualShaderNodeInput", X = n.X, Y = n.Y + 40 };
            gn.P("input_name", Quote("time"));
            st.Add(gn);
            st.Register(n, 0, gn.Id, 0);
            return;
        }
        var gn2 = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40 };
        var outs = new StringBuilder();
        var text = new StringBuilder();
        int port = 0;
        void AddOut(int slot, string name, string assignment, string comment = null)
        {
            outs.Append($"{slot},0,{name};");
            text.Append(assignment + (comment == null ? "" : " /* " + comment + " */") + "\n");
            port++;
        }
        AddOut(0, "Time", "Time = TIME;");
        if (UsesOutputSlot(n, 1, ctx)) AddOut(1, "SineTime", "SineTime = sin(TIME);");
        if (UsesOutput(n, 2, ctx)) AddOut(2, "CosineTime", "CosineTime = cos(TIME);");
        if (UsesOutput(n, 3, ctx)) AddOut(3, "DeltaTime", "DeltaTime = 0.0;", "no DELTA in Godot spatial");
        if (UsesOutput(n, 4, ctx)) AddOut(4, "SmoothDelta", "SmoothDelta = 0.0;", "no DELTA in Godot spatial");
        gn2.P("outputs", Quote(outs.ToString()));
        gn2.P("expression", Quote(text.ToString().Trim()));
        gn2.P("size", $"Vector2({F(240f)}, {F(160f)})");
        st.Add(gn2);
        st.Notes.Add("Unity DeltaTime outputs return 0 (no spatial-shader equivalent)");
    }

    static bool UsesOutput(NodeInfo n, int slot, EdgeCtx ctx) => UsesOutputSlot(n, slot, ctx);

    static bool UsesOutputSlot(NodeInfo n, int slot, EdgeCtx ctx) => GraphHasConsumer(n, slot, ctx.Graph);

    static void ConvertUv(Stage st, NodeInfo n)
    {
        int channel = 0;
        try { channel = n.Doc.GetProperty("m_UVChannel").GetInt32(); }
        catch { }
        var gn = new GNode { Type = "VisualShaderNodeInput", X = n.X, Y = n.Y + 40 };
        gn.P("input_name", Quote(channel switch { 1 => "uv2", _ => "uv" }));
        if (channel > 1) st.Notes.Add("Unity UV channel " + channel + " exported as uv (no Godot spatial equivalent)");
        st.Add(gn);
        st.Register(n, OutSlotIdx(n), gn.Id, 0);
    }

    static void ConvertSample(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity Sample Texture 2D: outputs RGBA(0) R(1) G(2) B(3) A(4);
        // inputs Texture(5) UV(6) Sampler(7).
        var feeder = ctx.Feeder(n, idxTextureSlot(n));
        string paramName = null;
        if (feeder != null)
        {
            // The feeder property node may convert after this node (topo order is positional);
            // resolve its definition on the spot so binding never depends on order.
            if (feeder.From.Short == "PropertyNode" && feeder.From.PropDef == null)
                feeder.From.PropDef = ResolveProperty(ctx.Graph, feeder.From, new List<string>());
            if (feeder.From.PropDef != null &&
                feeder.From.PropDef.TName?.EndsWith("Texture2DShaderProperty", StringComparison.Ordinal) == true)
                paramName = SanitizeUniform(GetStr(feeder.From.PropDef.Doc, "m_Name") ?? "tex");
        }

        var param = new GNode { Type = "VisualShaderNodeTexture2DParameter", X = n.X - 180, Y = n.Y - 80 };
        var boundName = paramName ?? ("sg_" + SafeName(NodeTitle(n)) + "_tex");
        param.P("parameter_name", Quote(boundName));
        st.Add(param);
        if (paramName == null)
            st.Notes.Add($"Texture sample '{NodeTitle(n)}': no Texture2D property wired; uniform '{boundName}' is a placeholder");

        var tex = new GNode { Type = "VisualShaderNodeTexture", X = n.X, Y = n.Y + 40 };
        tex.P("source", "5"); // SOURCE_PORT: sample the wired sampler2D
        tex.P("texture_type", "0");
        st.Add(tex);
        st.Connect(param.Id, 0, tex.Id, 2);

        st.Register(n, 0, tex.Id, 0); // RGBA -> color
        var texCaptured = tex;
        var nCaptured = n;
        foreach (var (slot, ch) in new (int, string)[] { (1, "r"), (2, "g"), (3, "b"), (4, "a") })
        {
            int captSlot = slot;
            string captCh = ch;
            st.RegisterFactory(nCaptured, captSlot, () => SampleChannel(st, nCaptured, captSlot, captCh, texCaptured));
        }

        if (ctx.IsWired(n, 6))
        {
            inputMap.Set(n, 6, tex.Id, 0);
        }
        else
        {
            var uvIn = new GNode { Type = "VisualShaderNodeInput", X = n.X - 180, Y = n.Y + 40 };
            uvIn.P("input_name", Quote("uv"));
            st.Add(uvIn);
            st.Connect(uvIn.Id, 0, tex.Id, 0);
        }
        // Unity's Sampler slot (7) is not ported: Godot's texture node has no separate sampler.
    }

    static (int id, int port) SampleChannel(Stage st, NodeInfo n, int slot, string channel, GNode tex)
    {
        var ex = new GNode { Type = "VisualShaderNodeExpression", X = n.X + 200, Y = n.Y + 80 * slot };
        ex.P("inputs", Quote($"0,{PTVec4},k_t;"));
        ex.P("outputs", Quote($"0,0,k_v;"));
        ex.P("expression", Quote($"k_v = k_t.{channel};"));
        ex.P("size", $"Vector2({F(180f)}, {F(80f)})");
        st.Add(ex);
        st.Connect(tex.Id, 0, ex.Id, 0);
        st.Register(n, slot, ex.Id, 0);
        return (ex.Id, 0);
    }

    static int idxTextureSlot(NodeInfo n) => n.Slots.FirstOrDefault(s => s.Name == "Texture")?.Index ?? 5;

    static void ConvertBranch(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity Branch: Predicate(0) True(1) False(2) Out(3) -> Godot Switch: value(0) true(1) false(2).
        var outType = OutType(n);
        int opType = outType switch
        {
            PTScalar => 0, PTInt => 1, PTUint => 2, PTVec2 => 3, PTVec3 => 4, PTVec4 => 5, PTBool => 6, _ => 0
        };
        var gn = new GNode { Type = "VisualShaderNodeSwitch", X = n.X, Y = n.Y + 40 };
        gn.P("op_type", opType.ToString());
        st.Add(gn);
        st.Register(n, 3, gn.Id, 0);
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
        MapInput(st, n, 1, gn.Id, 1, inputMap, ctx);
        MapInput(st, n, 2, gn.Id, 2, inputMap, ctx);
    }

    static void ConvertDistance(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        var inType = PortTypeOfSlot(SlotAt(n, 0));
        var gn = new GNode { Type = "VisualShaderNodeVectorDistance", X = n.X, Y = n.Y + 40 };
        gn.P("op_type", OpTypeOf(inType).ToString());
        st.Add(gn);
        st.Register(n, 2, gn.Id, 0);
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
        MapInput(st, n, 1, gn.Id, 1, inputMap, ctx);
    }

    static void ConvertRotate(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity Rotate: UV(0) Center(1) Rotation(2) Out(3) — radians.
        var gn = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40 };
        gn.P("inputs", Quote($"0,{PTVec2},k_u;1,{PTVec2},k_c;2,0,k_r;"));
        gn.P("outputs", Quote($"0,{PTVec2},k_o;"));
        gn.P("expression", Quote(
            "vec2 k_d = k_u - k_c;\n" +
            "k_d = vec2(k_d.x * cos(k_r) - k_d.y * sin(k_r), k_d.x * sin(k_r) + k_d.y * cos(k_r));\n" +
            "k_o = k_d + k_c;"));
        gn.P("size", $"Vector2({F(260f)}, {F(160f)})");
        st.Add(gn);
        st.Register(n, 3, gn.Id, 0);
        MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
        MapInput(st, n, 1, gn.Id, 1, inputMap, ctx);
        MapInput(st, n, 2, gn.Id, 2, inputMap, ctx);
    }

    static void ConvertNoise(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx, GraphState state, bool voronoi)
    {
        state.GlobalFns[voronoi ? "sgk_voronoi" : "sgk_gradient_noise"] =
            voronoi ? VoronoiGlsl : GradientNoiseGlsl;
        if (voronoi)
        {
            // Unity Voronoi: UV(0) AngleOffset(1) CellDensity(2); outputs Out(3), Cells(4).
            var gn = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40 };
            gn.P("inputs", Quote($"0,{PTVec2},k_u;1,0,k_a;2,0,k_d;"));
            gn.P("outputs", Quote($"0,0,k_od;1,{PTVec3},k_oc;"));
            gn.P("expression", Quote(
                "vec3 k_v = sgk_voronoi(k_u, k_a, k_d);\n" +
                "k_od = k_v.x;\n" +
                "k_oc = vec3(k_v.y);"));
            gn.P("size", $"Vector2({F(260f)}, {F(150f)})");
            st.Add(gn);
            st.Register(n, 3, gn.Id, 0);
            st.Register(n, 4, gn.Id, 1);
            MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
            MapInput(st, n, 1, gn.Id, 1, inputMap, ctx);
            MapInput(st, n, 2, gn.Id, 2, inputMap, ctx);
            st.Notes.Add("Voronoi via Expression (sgk_voronoi); Unity's Cells colour exported as grayscale");
        }
        else
        {
            // Unity Gradient Noise: UV(0) Scale(1); Out(2).
            var gn = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40 };
            gn.P("inputs", Quote($"0,{PTVec2},k_u;1,0,k_s;"));
            gn.P("outputs", Quote($"0,0,k_o;"));
            gn.P("expression", Quote("k_o = sgk_gradient_noise(k_u, k_s);"));
            gn.P("size", $"Vector2({F(240f)}, {F(110f)})");
            st.Add(gn);
            st.Register(n, 2, gn.Id, 0);
            MapInput(st, n, 0, gn.Id, 0, inputMap, ctx);
            MapInput(st, n, 1, gn.Id, 1, inputMap, ctx);
            st.Notes.Add("Gradient Noise via Expression (sgk_gradient_noise; Unity's hash approximated)");
        }
    }

    /// <summary>Emit a global GLSL function once per graph (registry keyed on the graph state).</summary>
    static void AddGlobalFn(Stage st, EdgeCtx ctx, GraphState state, string name, string glsl)
    {
        state.GlobalFns[name] = glsl;
    }

    static void ConvertCamera(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity Camera: Position(0) Direction(1) Orthographic(2) Near(3) Far(4) ZSign(5) Width(6) Height(7).
        var pos = new GNode { Type = "VisualShaderNodeInput", X = n.X, Y = n.Y + 40 };
        pos.P("input_name", Quote("camera_position_world"));
        st.Add(pos);
        st.Register(n, 0, pos.Id, 0);

        var dir = new GNode { Type = "VisualShaderNodeInput", X = n.X - 40, Y = n.Y + 120 };
        dir.P("input_name", Quote("camera_direction_world"));
        st.Add(dir);
        st.Register(n, 1, dir.Id, 0);

        if (UsesOutput(n, 4, ctx))
        {
            var far = new GNode { Type = "VisualShaderNodeInput", X = n.X - 80, Y = n.Y + 200 };
            far.P("input_name", Quote("clip_space_far"));
            st.Add(far);
            st.Register(n, 4, far.Id, 0);
        }
        foreach (var (slot, label) in new (int, string)[]
                 { (2, "Orthographic"), (3, "Near Plane"), (5, "Z Buffer Sign"), (6, "Width"), (7, "Height") })
        {
            if (!UsesOutput(n, slot, ctx)) continue;
            int capturedSlot = slot;
            string capturedLabel = label;
            st.RegisterFactory(n, slot, () =>
            {
                var ex = new GNode { Type = "VisualShaderNodeExpression", X = n.X - 160 - 60 * capturedSlot, Y = n.Y + 260 };
                ex.P("outputs", Quote("0,0,k_o;"));
                ex.P("expression", Quote(
                    capturedSlot == 6 ? "k_o = VIEWPORT_SIZE.x;" :
                    capturedSlot == 7 ? "k_o = VIEWPORT_SIZE.y;" :
                    $"k_o = 0.0; /* Unity Camera '{capturedLabel}': no Godot equivalent */"));
                ex.P("size", $"Vector2({F(200f)}, {F(90f)})");
                st.Add(ex);
                st.Register(n, capturedSlot, ex.Id, 0);
                st.Notes.Add($"Camera '{capturedLabel}' approximated" +
                             (capturedSlot is 6 or 7 ? " with VIEWPORT_SIZE" : " as 0"));
                return (ex.Id, 0);
            });
        }
    }

    static void ConvertPosition(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // Unity space: 2 = object (default), 1 = world.
        int space = TryInt(n, "m_SlotSetting_m_Space", 2);
        if (space == 1)
        {
            // World position: model the Unity node with an Expression over Godot's own inputs.
            var inNode = new GNode { Type = "VisualShaderNodeInput", X = n.X - 120, Y = n.Y + 40 };
            inNode.P("input_name", Quote("vertex"));
            st.Add(inNode);
            var gn = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40 };
            gn.P("inputs", Quote($"0,{PTVec3},k_v;"));
            gn.P("outputs", Quote($"0,{PTVec3},k_o;"));
            gn.P("expression", Quote(st.Name == "vertex"
                ? "k_o = (MODEL_MATRIX * vec4(k_v, 1.0)).xyz;"
                : "k_o = (INV_VIEW_MATRIX * vec4(k_v, 1.0)).xyz;"));
            gn.P("size", $"Vector2({F(260f)}, {F(110f)})");
            st.Add(gn);
            st.Connect(inNode.Id, 0, gn.Id, 0);
            st.Register(n, 0, gn.Id, 0);
            st.Notes.Add("World Position via Expression (MODEL_MATRIX / INV_VIEW_MATRIX)");
            return;
        }
        ConvertInputNode(st, n, "vertex", st.Name == "fragment"
            ? "Object-space Position in the fragment stage exported as Godot 'vertex' (VIEW space there)"
            : null);
    }

    static void ConvertInputNode(Stage st, NodeInfo n, string inputName, string note)
    {
        var gn = new GNode { Type = "VisualShaderNodeInput", X = n.X, Y = n.Y + 40 };
        gn.P("input_name", Quote(inputName));
        if (note != null) st.Notes.Add(note);
        st.Add(gn);
        st.Register(n, OutSlotIdx(n), gn.Id, 0);
    }

    static void ConvertTransformMatrix(Stage st, NodeInfo n)
    {
        string matrix = "model_matrix";
        try
        {
            matrix = n.Doc.GetProperty("m_MatrixType").GetInt32() switch
            {
                1 => "view_matrix",
                2 => "projection_matrix",
                3 => "inv_projection_matrix",
                4 => "inv_view_matrix",
                _ => "model_matrix",
            };
        }
        catch { }
        ConvertInputNode(st, n, matrix, null);
    }

    // ---- SubGraphNode (v1: documented stub) -------------------------------------------------

    static void ConvertSubGraphNode(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        // The referenced .shadersubgraph converts on its own (its outputs map onto the closest
        // fragment ports); inlining it here is future work — for now the node becomes a stub so
        // the surrounding graph stays visible, and the note says exactly what is lost.
        var gn = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40, Stub = true };
        var ins = new StringBuilder();
        var outs = new StringBuilder();
        var text = new StringBuilder();
        int inIdx = 0;
        foreach (var s in n.Slots.Where(s => !s.IsOutput))
        {
            ins.Append($"{s.Index},{PortTypeOfSlot(s)},k_in{inIdx};");
            MapInput(st, n, s.Index, gn.Id, inIdx, inputMap, ctx);
            inIdx++;
        }
        int outIdx = 0;
        foreach (var s in n.Slots.Where(s => s.IsOutput))
        {
            outs.Append($"{s.Index},{PortTypeOfSlot(s)},k_out{outIdx};");
            text.Append($"k_out{outIdx} = 0.0; /* SubGraph node '{NodeTitle(n)}' — see the subgraph's own .tres */\n");
            st.Register(n, s.Index, gn.Id, outIdx);
            outIdx++;
        }
        gn.P("inputs", Quote(ins.ToString()));
        gn.P("outputs", Quote(outs.ToString()));
        gn.P("expression", Quote(text.ToString().Trim()));
        gn.P("size", $"Vector2({F(260f)}, {F(150f)})");
        st.Add(gn);
        st.Notes.Add($"SubGraph node '{NodeTitle(n)}' stubbed with zero outputs — " +
                     "the referenced .shadersubgraph is converted separately");
    }

    static void ConvertCustomFunction(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx)
    {
        var fnName = GetStr(n.Doc, "m_FunctionName") ?? NodeTitle(n);
        var gn = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40, Stub = true };
        var ins = new StringBuilder();
        var outs = new StringBuilder();
        var text = new StringBuilder();
        int inIdx = 0;
        foreach (var s in n.Slots.Where(s => !s.IsOutput))
        {
            ins.Append($"{s.Index},{PortTypeOfSlot(s)},k_in{inIdx};");
            MapInput(st, n, s.Index, gn.Id, inIdx, inputMap, ctx);
            inIdx++;
        }
        int outIdx = 0;
        foreach (var s in n.Slots.Where(s => s.IsOutput))
        {
            outs.Append($"{s.Index},{PortTypeOfSlot(s)},k_out{outIdx};");
            text.Append($"k_out{outIdx} = " + DefaultValueText(PortTypeOfSlot(s)) +
                        $" /* Unity CustomFunction '{fnName}' body not ported */;\n");
            st.Register(n, s.Index, gn.Id, outIdx);
            outIdx++;
        }
        gn.P("inputs", Quote(ins.ToString()));
        gn.P("outputs", Quote(outs.ToString()));
        gn.P("expression", Quote(text.ToString().Trim()));
        gn.P("size", $"Vector2({F(240f)}, {F(140f)})");
        st.Add(gn);
        st.Notes.Add($"CustomFunction '{fnName}' stubbed ({inIdx} in / {outIdx} out; Unity body does not port)");
    }

    static void ConvertUnknown(Stage st, NodeInfo n, InputMap inputMap, EdgeCtx ctx, string reason)
    {
        var gn = new GNode { Type = "VisualShaderNodeExpression", X = n.X, Y = n.Y + 40, Stub = true };
        var inSlots = n.Slots.Where(s => !s.IsOutput).ToList();
        var outSlots = n.Slots.Where(s => s.IsOutput).ToList();
        var ins = new StringBuilder();
        var outs = new StringBuilder();
        var text = new StringBuilder();
        for (int i = 0; i < inSlots.Count; i++)
        {
            var s = inSlots[i];
            ins.Append($"{s.Index},{PortTypeOfSlot(s)},k_in{i};");
            MapInput(st, n, s.Index, gn.Id, i, inputMap, ctx);
        }
        for (int i = 0; i < outSlots.Count; i++)
        {
            var s = outSlots[i];
            outs.Append($"{s.Index},{PortTypeOfSlot(s)},k_out{i};");
            text.Append($"k_out{i} = " + DefaultValueText(PortTypeOfSlot(s)) + " /* unported Unity node */;\n");
            st.Register(n, s.Index, gn.Id, i);
        }
        gn.P("inputs", Quote(ins.ToString()));
        gn.P("outputs", Quote(outs.ToString()));
        gn.P("expression", Quote(text.ToString().Trim()));
        gn.P("size", $"Vector2({F(240f)}, {F(140f)})");
        st.Add(gn);
        st.Notes.Add($"unknown Unity node type '{n.TName}' stubbed (ports preserved)" +
                     (reason == null ? "" : $": {reason}"));
    }

    static string DefaultValueText(int portType) => portType switch
    {
        PTVec2 => "vec2(0.0)",
        PTVec3 => "vec3(0.0)",
        PTVec4 => "vec4(0.0)",
        PTInt or PTUint => "0",
        PTBool => "false",
        _ => "0.0",
    };

    // ---------------------------------------------------------------- block wiring

    static void WireBlock(Stage st, EdgeInfo e, Dictionary<string, int> blockPorts, string stageName)
    {
        // Modern context blocks carry their SurfaceDescription name in Title; legacy synthetic
        // copies (from the SubGraphOutputNode) carry the mapped SurfaceDescription name in Title.
        var blockName = (e.To.Title ?? "").Trim();
        if (!blockPorts.TryGetValue(blockName, out var portIdx))
        {
            st.BlocksUnsupported++;
            st.Notes.Add($"context block '{blockName}' dropped (no Godot output port for it)");
            return;
        }
        st.BlocksMapped++;
        var src = st.ResolvePort(e.From, e.FromSlot);
        if (src.id <= 0)
        {
            st.Notes.Add($"context block '{blockName}' had no converted source — its Unity default applies");
            return;
        }
        if (stageName == "fragment" && blockName == "SurfaceDescription.Smoothness")
        {
            // Unity writes smoothness; Godot takes roughness. 1 - x via ONEMINUS.
            var om = st.Add(new GNode
            {
                Type = "VisualShaderNodeFloatFunc", X = (e.To.X + 200), Y = e.To.Y,
            });
            om.P("function", "31");
            st.Connect(src.id, src.port, om.Id, 0);
            st.Connect(om.Id, 0, 0, portIdx);
            st.Notes.Add("Smoothness → Roughness inverted via FloatFunc");
            return;
        }
        st.Connect(src.id, src.port, 0, portIdx);
    }

    // ---------------------------------------------------------------- .tres emission

    static string EmitTres(Stage vtx, Stage frag)
    {
        var sb = new StringBuilder();
        sb.Append("[gd_resource type=\"VisualShader\" load_steps=").Append(vtx.Nodes.Count + frag.Nodes.Count + 1)
          .Append(" format=3]\n\n");

        foreach (var stage in new[] { vtx, frag })
        {
            foreach (var gn in stage.Nodes)
            {
                sb.Append("[sub_resource type=\"").Append(gn.Type).Append("\" id=\"").Append(SubId(stage, gn)).Append("\"]\n");
                foreach (var (name, value) in gn.Props)
                {
                    // size/input_ports/output_ports/expression live on the VisualShader itself
                    // (read at visual_shader.cpp _get_property_list), not on the sub-resource;
                    // class-level copies are ignored by the loader, so route them to the resource
                    // side when emitting.
                    if (name is "size" or "inputs" or "outputs" or "expression") continue;
                    if (value == null) continue;
                    sb.Append(name).Append(" = ").Append(value).Append('\n');
                }
                sb.Append('\n');
            }
        }

        sb.Append("[resource]\n");
        sb.Append("mode = 0\n");
        foreach (var stage in new[] { vtx, frag })
        {
            foreach (var gn in stage.Nodes)
            {
                sb.Append("nodes/").Append(stage.Name).Append('/').Append(gn.Id)
                  .Append("/node = SubResource(\"").Append(SubId(stage, gn)).Append("\")\n");
                sb.Append("nodes/").Append(stage.Name).Append('/').Append(gn.Id)
                  .Append("/position = Vector2(").Append(F(gn.X)).Append(", ").Append(F(gn.Y)).Append(")\n");
                foreach (var (name, value) in gn.Props)
                {
                    if (name is not ("size" or "inputs" or "outputs" or "expression")) continue;
                    if (value == null) continue;
                    var resName = name switch
                    {
                        "inputs" => "input_ports",   // Godot 4.7: GroupBase port strings are named
                        "outputs" => "output_ports", // input_ports/output_ports at resource level
                        _ => name,
                    };
                    sb.Append("nodes/").Append(stage.Name).Append('/').Append(gn.Id)
                      .Append('/').Append(resName).Append(" = ").Append(value).Append('\n');
                }
            }
            if (stage.Connections.Count > 0)
            {
                sb.Append("nodes/").Append(stage.Name).Append("/connections = PackedInt32Array(");
                bool first = true;
                foreach (var c in stage.Connections)
                {
                    if (!first) sb.Append(", ");
                    first = false;
                    sb.Append(c[0]).Append(", ").Append(c[1]).Append(", ").Append(c[2]).Append(", ").Append(c[3]);
                }
                sb.Append(")\n");
            }
        }
        return sb.ToString();
    }

    // Sub-resource ids must be unique across stages (both stages share the one .tres id space);
    // node ids themselves are per-stage in Godot, so the prefix carries the stage.
    static string SubId(Stage stage, GNode gn) => $"VS{stage.Name[0]}{gn.Id}";

    // ---------------------------------------------------------------- parsing

    static Dictionary<string, string> BuildGuidIndex(string sourceDir)
    {
        var guidToFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in Directory.EnumerateFiles(sourceDir, "*.meta", SearchOption.AllDirectories))
        {
            try
            {
                foreach (var line in File.ReadLines(meta))
                {
                    if (line.StartsWith("guid:", StringComparison.Ordinal))
                    {
                        guidToFile[line.Substring(5).Trim()] = meta[..^".meta".Length];
                        break;
                    }
                }
            }
            catch { }
        }
        return guidToFile;
    }

    static GraphInfo ParseGraph(string path)
    {
        // Format sniff: the legacy form's markers (m_SerializedProperties / m_SerializableNodes)
        // can sit past the first 256 bytes, so scan a generous prefix (32K covers every marker
        // seen in this tree; the modern form's own keys appear within it either way).
        var head = new char[32768];
        int read = 0;
        using (var sr = new StreamReader(path))
        {
            read = sr.ReadBlock(head, 0, head.Length);
        }
        var headText = new string(head, 0, read);
        return headText.Contains("m_SerializedProperties") || headText.Contains("m_SerializableNodes")
            ? ParseLegacy(path)
            : ParseModern(path);
    }

    // ---- modern MultiJson ------------------------------------------------------------------

    /// <summary>
    /// Unity's MultiJson writes one JSON value after another in the same file (node docs, slot
    /// docs, property docs). System.Text.Json can parse one value that starts at any offset —
    /// so the docs are split by a depth-counting scanner outside strings, then parsed one at a
    /// time.
    /// </summary>
    static List<JsonElement> ParseConcatenated(string text)
    {
        var docs = new List<JsonElement>();
        int i = 0, n = text.Length;
        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(text[i])) i++;
            if (i >= n) break;
            int depth = 0;
            bool inStr = false, esc = false;
            int j = i;
            for (; j < n; j++)
            {
                char c = text[j];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '{' || c == '[') depth++;
                else if (c == '}' || c == ']')
                {
                    depth--;
                    if (depth == 0) { j++; break; }
                }
            }
            if (j <= i) break;
            docs.Add(JsonDocument.Parse(text.Substring(i, j - i)).RootElement.Clone());
            i = j;
        }
        return docs;
    }

    static GraphInfo ParseModern(string path)
    {
        var docs = ParseConcatenated(File.ReadAllText(path));
        var g = new GraphInfo { Modern = true };
        if (docs.Count == 0) throw new InvalidDataException("no JSON documents in " + path);
        var root = docs[0];

        var pool = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var d in docs.Skip(1))
        {
            if (d.ValueKind != JsonValueKind.Object) continue;
            var oid = d.TryGetProperty("m_ObjectId", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString() : null;
            if (oid != null && !pool.ContainsKey(oid)) pool[oid] = d;
        }

        var nodesByRef = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);
        var slotOwners = new Dictionary<string, NodeInfo>(StringComparer.Ordinal);

        foreach (var ref0 in root.GetProperty("m_Nodes").EnumerateArray())
        {
            var nid = ref0.GetProperty("m_Id").GetString();
            if (!pool.TryGetValue(nid, out var doc)) continue;
            var node = new NodeInfo { Id = nid, Doc = doc, TName = doc.GetProperty("m_Type").GetString() };
            ReadNodeBasics(node, doc);
            var slots = new List<SlotInfo>();
            if (doc.TryGetProperty("m_Slots", out var slotArr))
            {
                int idx = 0;
                foreach (var sr in slotArr.EnumerateArray())
                {
                    var sid = sr.GetProperty("m_Id").GetString();
                    var sdoc = pool.TryGetValue(sid, out var sd) ? sd : default;
                    slots.Add(new SlotInfo
                    {
                        Index = idx,
                        TName = SlotType(sdoc),
                        IsOutput = SlotIsOutput(sdoc),
                        Name = SlotName(sdoc),
                        Doc = sdoc,
                    });
                    if (sid != null)
                    {
                        if (!slotOwners.ContainsKey(sid)) slotOwners[sid] = node;
                    }
                    idx++;
                }
            }
            node.Slots = slots.ToArray();
            g.Nodes.Add(node);
            if (!nodesByRef.ContainsKey(nid)) nodesByRef[nid] = node;
        }

        foreach (var pref in root.GetProperty("m_Properties").EnumerateArray())
        {
            var pid = pref.GetProperty("m_Id").GetString();
            if (pool.TryGetValue(pid, out var pdoc))
            {
                var prop = new NodeInfo { Id = pid, TName = pdoc.GetProperty("m_Type").GetString(), Doc = pdoc };
                ReadNodeBasics(prop, pdoc);
                prop.Title = GetStr(pdoc, "m_Name") ?? pid;
                g.Props.Add(prop);
            }
        }

        foreach (var er in root.GetProperty("m_Edges").EnumerateArray())
        {
            try
            {
                var fromId = er.GetProperty("m_OutputSlot").GetProperty("m_Node").GetProperty("m_Id").GetString();
                var fromSlot = er.GetProperty("m_OutputSlot").GetProperty("m_SlotId").GetInt32();
                var toId = er.GetProperty("m_InputSlot").GetProperty("m_Node").GetProperty("m_Id").GetString();
                var toSlot = er.GetProperty("m_InputSlot").GetProperty("m_SlotId").GetInt32();
                if (!nodesByRef.TryGetValue(fromId, out var from)) continue;
                if (!nodesByRef.TryGetValue(toId, out var to)) continue;
                g.Edges.Add(new EdgeInfo { From = from, FromSlot = fromSlot, To = to, ToSlot = toSlot });
            }
            catch { }
        }

        foreach (var (field, target) in new[] { ("m_VertexContext", g.VertexBlocks), ("m_FragmentContext", g.FragmentBlocks) })
        {
            if (!root.TryGetProperty(field, out var ctx)) continue;
            if (!ctx.TryGetProperty("m_Blocks", out var arr)) continue;
            foreach (var b in arr.EnumerateArray())
            {
                var bid = b.GetProperty("m_Id").GetString();
                if (nodesByRef.TryGetValue(bid, out var bnode)) target.Add(bnode);
            }
        }

        // Modern subgraphs: m_OutputNode points at their SubGraphOutputNode — same synthesis as
        // the legacy form so .shadersubgraph files convert standalone.
        if (root.TryGetProperty("m_OutputNode", out var on) && on.ValueKind == JsonValueKind.Object &&
            on.TryGetProperty("m_Id", out var onid) && onid.ValueKind == JsonValueKind.String &&
            onid.GetString() is { Length: > 0 } outId && nodesByRef.TryGetValue(outId, out var outNode) &&
            outNode.Short == "SubGraphOutputNode")
            SynthesizeSubOutputBlocks(g, outNode);

        if (root.TryGetProperty("m_Path", out var p) && p.ValueKind == JsonValueKind.String)
            g.Path = p.GetString();

        return g;
    }

    static void ReadNodeBasics(NodeInfo node, JsonElement doc)
    {
        try
        {
            node.Title = doc.TryGetProperty("m_Name", out var nm) && nm.ValueKind == JsonValueKind.String
                ? nm.GetString() : "";
            var pos = doc.GetProperty("m_DrawState").GetProperty("m_Position");
            node.X = pos.GetProperty("x").GetSingle();
            node.Y = pos.GetProperty("y").GetSingle();
        }
        catch { }
    }

    static string SlotType(JsonElement sdoc)
    {
        if (sdoc.ValueKind != JsonValueKind.Object) return null;
        return sdoc.TryGetProperty("m_Type", out var t) ? t.GetString() : null;
    }

    static bool SlotIsOutput(JsonElement sdoc)
    {
        if (sdoc.ValueKind != JsonValueKind.Object) return false;
        return sdoc.TryGetProperty("m_SlotType", out var t) && t.GetInt32() == 1;
    }

    static string SlotName(JsonElement sdoc)
    {
        if (sdoc.ValueKind != JsonValueKind.Object) return null;
        if (sdoc.TryGetProperty("m_ShaderOutputName", out var n) && n.ValueKind == JsonValueKind.String)
            return n.GetString();
        if (sdoc.TryGetProperty("m_DisplayName", out var d) && d.ValueKind == JsonValueKind.String)
            return d.GetString();
        return null;
    }

    // ---- legacy format ---------------------------------------------------------------------

    static GraphInfo ParseLegacy(string path)
    {
        var root = JsonDocument.Parse(FirstJsonDocument(File.ReadAllText(path))).RootElement;
        var g = new GraphInfo { Modern = false };

        // Properties
        var propsByGuid = new Dictionary<string, NodeInfo>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("m_SerializedProperties", out var props))
            foreach (var pel in props.EnumerateArray())
            {
                var data = InnerData(pel);
                var guid = GetStr(data, "m_GuidSerialized") ?? GetStr(data, "m_Guid");
                if (guid == null) continue;
                var prop = new NodeInfo { Id = guid, TName = TypeInfo(pel), Doc = data };
                prop.Title = GetStr(data, "m_Name") ?? guid;
                propsByGuid[guid] = prop;
                g.Props.Add(prop);
            }

        var nodesByGuid = new Dictionary<string, NodeInfo>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("m_SerializableNodes", out var nodesArr))
            foreach (var nel in nodesArr.EnumerateArray())
            {
                var data = InnerData(nel);
                var guid = GetStr(data, "m_GuidSerialized");
                if (guid == null) continue;
                var node = new NodeInfo { Id = guid, TName = TypeInfo(nel), Doc = data };
                ReadNodeBasics(node, data);
                var slots = new List<SlotInfo>();
                if (data.TryGetProperty("m_SerializableSlots", out var slotArr))
                {
                    int idx = 0;
                    foreach (var sr in slotArr.EnumerateArray())
                    {
                        var sdoc = InnerData(sr);
                        slots.Add(new SlotInfo
                        {
                            Index = idx,
                            TName = sdoc.TryGetProperty("_typeInfoFullName_", out var t1) ? t1.GetString() : TypeInfo(sr),
                            IsOutput = sdoc.TryGetProperty("m_SlotType", out var st2) && st2.GetInt32() == 1,
                            Name = SlotName(sdoc),
                            Doc = sdoc,
                        });
                        idx++;
                    }
                }
                node.Slots = slots.ToArray();
                g.Nodes.Add(node);
                nodesByGuid[guid] = node;
            }

        if (root.TryGetProperty("m_SerializableEdges", out var edgesArr))
            foreach (var eel in edgesArr.EnumerateArray())
            {
                var data = InnerData(eel);
                try
                {
                    var fromId = data.GetProperty("m_OutputSlot").GetProperty("m_NodeGUIDSerialized").GetString();
                    var fromSlot = data.GetProperty("m_OutputSlot").GetProperty("m_SlotId").GetInt32();
                    var toId = data.GetProperty("m_InputSlot").GetProperty("m_NodeGUIDSerialized").GetString();
                    var toSlot = data.GetProperty("m_InputSlot").GetProperty("m_SlotId").GetInt32();
                    if (!nodesByGuid.TryGetValue(fromId, out var from)) continue;
                    if (!nodesByGuid.TryGetValue(toId, out var to)) continue;
                    g.Edges.Add(new EdgeInfo { From = from, FromSlot = fromSlot, To = to, ToSlot = toSlot });
                }
                catch { }
            }

        // Subgraph outputs become synthetic fragment context blocks so the full-graph
        // machinery (reachability, block wiring) applies unchanged.
        NodeInfo outNode = null;
        if (root.TryGetProperty("m_ActiveOutputNodeGuidSerialized", out var active) &&
            active.ValueKind == JsonValueKind.String && active.GetString() is { Length: > 0 } ag &&
            nodesByGuid.TryGetValue(ag, out var ao)) outNode = ao;
        if (outNode == null)
            outNode = g.Nodes.FirstOrDefault(n => n.Short == "SubGraphOutputNode");
        if (outNode != null)
            SynthesizeSubOutputBlocks(g, outNode);

        if (root.TryGetProperty("m_Path", out var p) && p.ValueKind == JsonValueKind.String)
            g.Path = p.GetString();

        return g;
    }

    /// <summary>
    /// A subgraph's SubGraphOutputNode is its output interface; standing alone (.shadersubgraph),
    /// its slots become synthetic fragment context blocks (names normalized through
    /// LegacyOutAliases to the SurfaceDescription.* the block-wiring path expects) and its
    /// incoming edges are retargeted onto the copies. Shared by both parse paths so modern
    /// subgraphs convert standalone the same way legacy ones do.
    /// </summary>
    static void SynthesizeSubOutputBlocks(GraphInfo g, NodeInfo outNode)
    {
        foreach (var s in outNode.Slots)
        {
            if (s.Name == null) continue;
            if (!LegacyOutAliases.TryGetValue(s.Name, out var mapped)) mapped = "SurfaceDescription.BaseColor";
            var copy = new NodeInfo
            {
                Id = outNode.Id + "#" + s.Index,
                TName = "UnityEditor.ShaderGraph.BlockNode", // routed through the block-wiring path
                Title = mapped,
                X = outNode.X,
                Y = outNode.Y,
                Slots = new[] { new SlotInfo { Index = 0, IsOutput = false, Name = mapped, TName = s.TName, Doc = s.Doc } },
                Doc = outNode.Doc,
            };
            g.FragmentBlocks.Add(copy);
            g.Nodes.Add(copy);
        }
        // Edges into SubGraphOutputNode: retarget (node, slot) -> (the copy, 0).
        foreach (var e in g.Edges)
        {
            if (e.To != outNode) continue;
            var copy = g.FragmentBlocks.FirstOrDefault(c => c.Id == outNode.Id + "#" + e.ToSlot);
            if (copy != null)
            {
                e.To = copy;
                e.ToSlot = 0;
            }
        }
    }

    static string TypeInfo(JsonElement envelope)
        => envelope.ValueKind == JsonValueKind.Object && envelope.TryGetProperty("typeInfo", out var ti) &&
           ti.TryGetProperty("fullName", out var fn) ? fn.GetString() : null;

    static JsonElement InnerData(JsonElement envelope)
    {
        var json = envelope.GetProperty("JSONnodeData").GetString();
        return JsonDocument.Parse(json).RootElement;
    }

    static string FirstJsonDocument(string text)
    {
        // The legacy format is a single JSON object possibly followed by nothing.
        var trimmed = text.TrimStart();
        return trimmed;
    }

    // ---------------------------------------------------------------- GLSL library

    const string GradientNoiseGlsl =
@"vec2 sgk_grad_hash(vec2 p)
{
    p = vec2(dot(p, vec2(127.1, 311.7)), dot(p, vec2(269.5, 183.3)));
    return -1.0 + 2.0 * fract(sin(p) * 43758.5453123);
}

float sgk_gradient_noise(vec2 uv, float scale)
{
    vec2 p = uv * scale;
    vec2 i = floor(p);
    vec2 f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(dot(sgk_grad_hash(i + vec2(0.0, 0.0)), f - vec2(0.0, 0.0)),
                   dot(sgk_grad_hash(i + vec2(1.0, 0.0)), f - vec2(1.0, 0.0)), u.x),
               mix(dot(sgk_grad_hash(i + vec2(0.0, 1.0)), f - vec2(0.0, 1.0)),
                   dot(sgk_grad_hash(i + vec2(1.0, 1.0)), f - vec2(1.0, 1.0)), u.x), u.y);
}
";

    const string VoronoiGlsl =
@"float sgk_vhash(vec2 p)
{
    p = fract(p * vec2(123.34, 345.45));
    p += dot(p, p + 34.345);
    return fract(p.x * p.y);
}

vec2 sgk_voronoi(vec2 uv, float angleOffset, float cellDensity)
{
    vec2 np = uv * cellDensity;
    vec2 ip = floor(np);
    vec2 fp = fract(np);
    float md = 8.0;
    float mr = 0.0;
    for (int j = -1; j <= 1; j++)
    {
        for (int i = -1; i <= 1; i++)
        {
            vec2 g = vec2(float(i), float(j));
            vec2 o = vec2(sgk_vhash(ip + g), sgk_vhash(ip + g + vec2(19.19, 27.27)));
            o = o + 0.02 * vec2(cos(angleOffset + 6.2831 * o.x), sin(angleOffset + 6.2831 * o.y));
            vec2 r = g + o - fp;
            float d = dot(r, r);
            if (d < md) { md = d; mr = o.x; }
        }
    }
    return vec2(sqrt(md), mr);
}
";

    // ---------------------------------------------------------------- small helpers

    // ---------------------------------------------------------------- input mapping

    /// <summary>
    /// Map one Unity input slot (slotIdx) onto a Godot input port (gnId:port). Wired slots are
    /// registered so the wiring pass connects them; unwired slots with a non-zero serialized
    /// value receive a fresh constant node wired immediately; zero/unreadable defaults rely on
    /// Godot's own unconnected defaults.
    /// </summary>
    static void MapInput(Stage st, NodeInfo n, int slotIdx, int gnId, int port, InputMap inputMap, EdgeCtx ctx)
    {
        var slot = SlotAt(n, slotIdx);
        if (slot != null && ctx.IsWired(n, slotIdx))
        {
            inputMap.Set(n, slotIdx, gnId, port);
            return;
        }
        var lit = SlotValueLiteral(slot);
        if (lit == null) return;
        var type = PortTypeOfSlot(slot);
        var cn = new GNode { X = n.X - 130, Y = n.Y + 70 + 40 * (slot?.Index ?? slotIdx) };
        switch (lit)
        {
            case "true":
            case "false":
                cn.Type = "VisualShaderNodeBooleanConstant";
                break;
            default:
                cn.Type = type switch
                {
                    PTVec2 => "VisualShaderNodeVec2Constant",
                    PTVec3 => "VisualShaderNodeVec3Constant",
                    PTVec4 => "VisualShaderNodeVec4Constant",
                    _ => "VisualShaderNodeFloatConstant",
                };
                break;
        }
        cn.P("constant", lit);
        st.Add(cn);
        st.Connect(cn.Id, 0, gnId, port);
        if (type == PTBool && cn.Type == "VisualShaderNodeBooleanConstant")
            st.Notes.Add($"input '{SlotTitle(n, slot?.Index ?? slotIdx)}' of '{NodeTitle(n)}' uses the slot's default ({lit})");
    }

    /// <summary>
    /// The serialized default of an unconnected slot as a Godot .tres literal, or null when the
    /// Unity default equals what Godot already supplies (zero / false).
    /// </summary>
    static string SlotValueLiteral(SlotInfo slot)
    {
        if (slot == null || slot.Doc.ValueKind != JsonValueKind.Object) return null;
        try
        {
            if (!slot.Doc.TryGetProperty("m_Value", out var v)) return null;
            switch (v.ValueKind)
            {
                case JsonValueKind.Number:
                    return Math.Abs(v.GetSingle()) < 1e-6f ? null : F(v.GetSingle());
                case JsonValueKind.Object:
                {
                    var vec = v.TryGetProperty("x", out _);
                    var col = !vec && v.TryGetProperty("r", out _);
                    if (!vec && !col) return null;
                    float a0 = vec ? TryGetF(v, "x") : TryGetF(v, "r");
                    float a1 = vec ? TryGetF(v, "y") : TryGetF(v, "g");
                    float a2 = vec ? TryGetF(v, "z") : TryGetF(v, "b");
                    float a3 = vec ? TryGetF(v, "w") : TryGetF(v, "a");
                    if (Math.Abs(a0) < 1e-6f && Math.Abs(a1) < 1e-6f && Math.Abs(a2) < 1e-6f) return null;
                    var type = PortTypeOfSlot(slot);
                    return type switch
                    {
                        PTVec2 => $"Vector2({F(a0)}, {F(a1)})",
                        PTVec3 => $"Vector3({F(a0)}, {F(a1)}, {F(a2)})",
                        PTVec4 => $"Vector4({F(a0)}, {F(a1)}, {F(a2)}, {F(a3)})",
                        PTBool => a0 != 0 ? "true" : "false",
                        _ => F(a0),
                    };
                }
                case JsonValueKind.True: return "true";
                default: return null;
            }
        }
        catch { return null; }
    }

    static float TryGetF(JsonElement v, string k)
    {
        try
        {
            if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty(k, out var x) &&
                x.ValueKind == JsonValueKind.Number)
                return x.GetSingle();
        }
        catch { }
        return 0f;
    }

    static string GetStr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static float GetNum(JsonElement e, string name)
    {
        try
        {
            var v = e.GetProperty(name);
            if (v.ValueKind == JsonValueKind.Number) return v.GetSingle();
            if (v.ValueKind == JsonValueKind.String) return float.Parse(v.GetString(), CultureInfo.InvariantCulture);
        }
        catch { }
        return 0f;
    }

    static bool GetBool(JsonElement e, string name)
    {
        try { return e.GetProperty(name).GetBoolean(); }
        catch { return false; }
    }

    static string VecLiteral(JsonElement e, string name, int comps)
    {
        try
        {
            var v = e.GetProperty(name);
            float rx = TryGetF(v, "x") != 0 || v.TryGetProperty("x", out _) ? TryGetF(v, "x") : TryGetF(v, "r");
            float ry = TryGetF(v, "y");
            if (ry == 0 && v.TryGetProperty("g", out _)) ry = TryGetF(v, "g");
            float rz = TryGetF(v, "z");
            if (rz == 0 && v.TryGetProperty("b", out _)) rz = TryGetF(v, "b");
            float rw = TryGetF(v, "w");
            if (rw == 0 && v.TryGetProperty("a", out _)) rw = TryGetF(v, "a");
            return comps switch
            {
                2 => $"Vector2({F(rx)}, {F(ry)})",
                3 => $"Vector3({F(rx)}, {F(ry)}, {F(rz)})",
                _ => $"Vector4({F(rx)}, {F(ry)}, {F(rz)}, {F(rw)})",
            };
        }
        catch
        {
            return comps switch { 2 => "Vector2(0, 0)", 3 => "Vector3(0, 0, 0)", _ => "Vector4(0, 0, 0, 0)" };
        }
    }

    static string ColorLiteral(JsonElement e, string name)
    {
        try
        {
            var v = e.GetProperty(name);
            float r = TryGetF(v, "r");
            float g = TryGetF(v, "g");
            float b = TryGetF(v, "b");
            float a = TryGetF(v, "a");
            if (r == 0 && g == 0 && b == 0 && !v.TryGetProperty("r", out _))
            {
                r = TryGetF(v, "x"); g = TryGetF(v, "y"); b = TryGetF(v, "z"); a = TryGetF(v, "w");
                if (a == 0 && !v.TryGetProperty("x", out _)) a = 1f;
            }
            else if (a == 0 && v.TryGetProperty("a", out _))
            {
                a = 0f;
            }
            return $"Color({F(r)}, {F(g)}, {F(b)}, {F(a)})";
        }
        catch { return "Color(0, 0, 0, 1)"; }
    }

    static int PortTypeOfSlot(SlotInfo s)
    {
        if (s == null) return PTScalar;
        var t = s.TName is null ? "" : s.TName[(s.TName.LastIndexOf('.') + 1)..];
        switch (t)
        {
            case "Vector1MaterialSlot": return PTScalar;
            case "Vector2MaterialSlot": return PTVec2;
            case "Vector3MaterialSlot": return PTVec3;
            case "Vector4MaterialSlot": return PTVec4;
            case "NormalMaterialSlot": return PTVec3;
            case "ColorRGBMaterialSlot": return PTVec3;
            case "ColorMaterialSlot": return PTVec4;
            case "BooleanMaterialSlot": return PTBool;
            case "Texture2DMaterialSlot": return 8;      // SAMPLER
            case "Texture2DArrayMaterialSlot": return 8;
            case "CubemapMaterialSlot": return 8;
            case "SamplerStateMaterialSlot": return 8;
            case "DynamicValueMaterialSlot": return DynamicValuePortType(s);
            default: return PTScalar;
        }
    }

    static int DynamicValuePortType(SlotInfo s)
    {
        try
        {
            var v = s.Doc.GetProperty("m_Value");
            if (v.TryGetProperty("e00", out _)) return PTTransform; // matrices (not used in graphs)
            if (v.TryGetProperty("x", out _) && v.TryGetProperty("w", out _)) return PTVec4;
            if (v.TryGetProperty("z", out _)) return PTVec3;
            if (v.TryGetProperty("y", out _)) return PTVec2;
            return PTScalar;
        }
        catch { return PTScalar; }
    }

    static int OpTypeOf(int portType) => portType switch { PTVec2 => 0, PTVec3 => 1, PTVec4 => 2, _ => 0 };
    static int OutType(NodeInfo n) => PortTypeOfSlot(n.Slots.FirstOrDefault(s => s.IsOutput));
    static SlotInfo SlotAt(NodeInfo n, int idx)
    {
        if (idx < 0 || idx >= n.Slots.Length) return null;
        return n.Slots[idx];
    }

    static string SanitizeUniform(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (c == '_' || char.IsWhiteSpace(c) || c == '/' || c == '.') sb.Append('_');
        }
        var s = sb.ToString().TrimEnd('_');
        if (s.Length == 0) return "unnamed";
        return char.IsAsciiDigit(s[0]) ? "_" + s : s;
    }

    static string SafeName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in (name ?? "unnamed"))
            sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        var s = sb.ToString();
        return s.Length == 0 ? "unnamed" : s;
    }

    static string Quote(string s) => "\"" + Escape(s) + "\"";

    static string Escape(string s) => (s ?? "")
        .Replace("\\", "\\\\")
        .Replace("\"", "\\\"")
        .Replace("\n", "\\n")
        .Replace("\r", "");

    static string F(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) return "0";
        return v.ToString("R", CultureInfo.InvariantCulture);
    }

    static int TryInt(NodeInfo n, string field, int fallback)
    {
        // Position nodes serialize space as nested m_SlotSetting.m_Space; this accessor is
        // deliberately tolerant because Unity moved the field across versions.
        try
        {
            var ss = n.Doc.GetProperty("m_SlotSetting");
            if (ss.TryGetProperty("m_Space", out var v)) return v.GetInt32();
        }
        catch { }
        return fallback;
    }

    // The single-expression helper used by Combine's RGB/RG fallbacks and other multi-line text.
}