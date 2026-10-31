using SN = System.Numerics;
using ASMatrix = AssetStudio.Matrix4x4;
using ASQ = AssetStudio.Quaternion;

namespace AssetStudio
{
    /// <summary>
    /// Unity (LH, Y-up) -> Godot / glTF (RH, Y-up) coordinate conversion.
    ///
    /// Z-flip mirror: F = diag(1, 1, -1), det = -1 (a reflection, NOT a rotation).
    ///   position/direction : (x, y, z) -> (x, y, -z)
    ///   rotation           : q -> (-x, -y, z, w)   (conjugation F*q*F; FlipQuat implements this)
    ///   transform matrix   : M -> F * M * F
    ///
    /// Why the mirror and not a proper rotation (e.g. the 180-deg X rotation
    /// F = diag(1,-1,-1) that stood here on 2026-10-01): a proper rotation
    /// conjugation maps Unity's up (+Y) to Godot's DOWN (-Y). The whole world
    /// would render rotated 180 deg about X - floor above, ceiling below. The
    /// mirror keeps Y and every exported artefact agrees with it:
    ///
    ///   - Ground truth from the game: the Unity runtime dump (scene_dumps/scene/
    ///     MainMap.full.json) puts the spawn at (-175.088, +17.824, +315.579) and
    ///     KodotKare/Main.gd - written to "match the live Unity clean-spawn camera
    ///     for visual parity" - uses (-175.060, +18.212, -315.601). X and Y match,
    ///     Z is negated. A 180-deg X mapping would put that camera 35 m under the map.
    ///   - port_agent's working pipeline (tscn_converter.py) is (x, y, -z).
    ///   - Every GLB exported to date was authored with (x, y, -z) vertices.
    ///
    /// Because F is a REFLECTION (det -1), mirroring positions reverses apparent
    /// triangle winding: GltfExporter.BuildMesh must emit each triangle REVERSED
    /// ((a, c, b) - measured in README_EXPORT_FIXES 20.4: skinned meshes go from
    /// 0% to 100% winding-vs-normal agreement). Do not "simplify" F into a proper
    /// rotation without also re-verifying that winding, the tangent handedness
    /// negation in GltfExporter, and every already-exported GLB.
    /// </summary>
    public static class CoordinateConverter
    {
        public static readonly SN.Matrix4x4 Flip = new SN.Matrix4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1);
        // F is an involution (F*F = I) and symmetric, so FlipInverse == Flip.
        // Kept for API compatibility with older call sites.
        public static readonly SN.Matrix4x4 FlipInverse = SN.Matrix4x4.Transpose(Flip);

        public static SN.Vector3 ConvertPosition(float x, float y, float z) => new SN.Vector3(x, y, -z);
        public static SN.Vector3 ConvertDirection(float x, float y, float z) => new SN.Vector3(x, y, -z);

        /// <summary>
        /// Unity SRT matrix -> Godot local transform matrix. Input is in AssetStudio /
        /// System.Numerics storage convention (row 0 = math column 0), output uses the
        /// same convention; SharpGLTF writes it row-major, which glTF reads as the
        /// transposed (column-major) math matrix — i.e. exactly F * M_unity * F.
        /// </summary>
        public static SN.Matrix4x4 ConvertTransform(SN.Matrix4x4 unitySRT) => Flip * unitySRT * Flip;
        public static SN.Matrix4x4 ConvertTransform(ASMatrix unitySRT) =>
            Flip * new SN.Matrix4x4(unitySRT.M00, unitySRT.M10, unitySRT.M20, unitySRT.M30, unitySRT.M01, unitySRT.M11, unitySRT.M21, unitySRT.M31, unitySRT.M02, unitySRT.M12, unitySRT.M22, unitySRT.M32, unitySRT.M03, unitySRT.M13, unitySRT.M23, unitySRT.M33) * Flip;

        /// <summary>
        /// Unity quaternion -> Godot quaternion: conjugate the rotation matrix (F*M*F)
        /// and decompose. Equivalent to (-x, -y, z, w); the matrix path is kept so the
        /// result always matches ConvertTransform exactly.
        /// </summary>
        public static SN.Quaternion ConvertRotation(SN.Quaternion q)
        {
            if (q.LengthSquared() < 1e-8f) return SN.Quaternion.Identity;
            var rotated = ASMatrix.Rotate(new ASQ(q.X, q.Y, q.Z, q.W));
            var converted = Flip * new SN.Matrix4x4(rotated.M00, rotated.M10, rotated.M20, rotated.M30, rotated.M01, rotated.M11, rotated.M21, rotated.M31, rotated.M02, rotated.M12, rotated.M22, rotated.M32, rotated.M03, rotated.M13, rotated.M23, rotated.M33) * Flip;
            SN.Matrix4x4.Decompose(converted, out _, out var r, out _);
            return SN.Quaternion.Normalize(r);
        }
        public static SN.Quaternion ConvertRotation(ASQ q) => ConvertRotation(new SN.Quaternion(q.X, q.Y, q.Z, q.W));

        /// <summary>Direct F-conjugation of a quaternion: (x,y,z,w) -> (-x,-y,z,w).</summary>
        public static SN.Quaternion FlipQuat(SN.Quaternion q) => new SN.Quaternion(-q.X, -q.Y, q.Z, q.W);
    }
}
