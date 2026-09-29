// TestCLI/UnityMat.cs
// Minimal 4x4 matrix ops in Unity space: column-major float[16], column-vector convention
// (M[r][c] = m[c*4+r]). Used to compute top-level bone locals relative to their SMR node.

using System;

static class UnityMat
{
    public static float[] Identity() => new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

    /// <summary>Local TRS -> matrix (column-major).</summary>
    public static float[] FromTRS(float px, float py, float pz,
        float qx, float qy, float qz, float qw,
        float sx, float sy, float sz)
    {
        // Rotation from quaternion (standard formula; handedness is carried by usage).
        float xx = qx * qx, yy = qy * qy, zz = qz * qz;
        float xy = qx * qy, xz = qx * qz, yz = qy * qz, xw = qw * qx, yw = qw * qy, zw = qw * qz;
        var m = new float[16];
        // column 0 = sx * R_col0
        m[0] = sx * (1 - 2 * (yy + zz));
        m[1] = sx * (2 * (xy - zw));
        m[2] = sx * (2 * (xz + yw));
        // column 1 = sy * R_col1
        m[4] = sy * (2 * (xy + zw));
        m[5] = sy * (1 - 2 * (xx + zz));
        m[6] = sy * (2 * (yz - xw));
        // column 2 = sz * R_col2
        m[8] = sz * (2 * (xz - yw));
        m[9] = sz * (2 * (yz + xw));
        m[10] = sz * (1 - 2 * (xx + yy));
        // column 3 = translation
        m[3] = px; m[7] = py; m[11] = pz; m[15] = 1;
        return m;
    }

    /// <summary>Math product a * b (column-major).</summary>
    public static float[] Multiply(float[] a, float[] b)
    {
        var c = new float[16];
        for (int col = 0; col < 4; col++)
            for (int row = 0; row < 4; row++)
            {
                float sum = 0f;
                for (int k = 0; k < 4; k++) sum += a[k * 4 + row] * b[col * 4 + k];
                c[col * 4 + row] = sum;
            }
        return c;
    }

    /// <summary>Invert an affine matrix [R t; 0 1]. Returns null if singular.</summary>
    public static float[] InvertAffine(float[] m)
    {
        float r00 = m[0], r10 = m[1], r20 = m[2];
        float r01 = m[4], r11 = m[5], r21 = m[6];
        float r02 = m[8], r12 = m[9], r22 = m[10];
        float tx = m[3], ty = m[7], tz = m[11];

        // Cofactors of R (math indices).
        float c00 = r11 * r22 - r12 * r21;
        float c01 = r12 * r20 - r10 * r22;
        float c02 = r10 * r21 - r11 * r20;
        float det = r00 * c00 + r01 * c01 + r02 * c02;
        if (Math.Abs(det) < 1e-12f) return null;
        float d = 1f / det;

        // Rinv[i][j] = C[j][i] / det
        float i00 = c00 * d, i01 = (r02 * r21 - r01 * r22) * d, i02 = (r01 * r12 - r02 * r11) * d;
        float i10 = c01 * d, i11 = (r00 * r22 - r02 * r20) * d, i12 = (r02 * r10 - r00 * r12) * d;
        float i20 = c02 * d, i21 = (r01 * r20 - r00 * r21) * d, i22 = (r00 * r11 - r01 * r10) * d;

        // t' = -Rinv * t
        float txp = -(i00 * tx + i01 * ty + i02 * tz);
        float typ = -(i10 * tx + i11 * ty + i12 * tz);
        float tzp = -(i20 * tx + i21 * ty + i22 * tz);

        var outM = new float[16];
        outM[0] = i00; outM[1] = i10; outM[2] = i20; outM[3] = txp;
        outM[4] = i01; outM[5] = i11; outM[6] = i21; outM[7] = typ;
        outM[8] = i02; outM[9] = i12; outM[10] = i22; outM[11] = tzp;
        outM[15] = 1;
        return outM;
    }
}