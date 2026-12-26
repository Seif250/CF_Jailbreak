using System;

namespace CFESP
{
    public struct Vec3
    {
        public float X, Y, Z;

        public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }

        public bool IsFinite
        {
            get
            {
                return !(float.IsNaN(X) || float.IsNaN(Y) || float.IsNaN(Z)
                    || float.IsInfinity(X) || float.IsInfinity(Y) || float.IsInfinity(Z));
            }
        }

        public bool IsZero { get { return X == 0f && Y == 0f && Z == 0f; } }

        public static Vec3 operator +(Vec3 a, Vec3 b) { return new Vec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z); }
        public static Vec3 operator -(Vec3 a, Vec3 b) { return new Vec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static Vec3 operator *(Vec3 a, float s) { return new Vec3(a.X * s, a.Y * s, a.Z * s); }

        public float Length() { return (float)Math.Sqrt(X * X + Y * Y + Z * Z); }

        public static float Distance(Vec3 a, Vec3 b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }

    /// <summary>Row-major 4x4 float matrix, same layout as D3DXMATRIX / XMFLOAT4X4.</summary>
    public struct Mat4
    {
        public float M0, M1, M2, M3, M4, M5, M6, M7, M8, M9, M10, M11, M12, M13, M14, M15;

        public bool IsFinite
        {
            get
            {
                float[] a = { M0, M1, M2, M3, M4, M5, M6, M7, M8, M9, M10, M11, M12, M13, M14, M15 };
                for (int i = 0; i < 16; i++)
                {
                    if (float.IsNaN(a[i]) || float.IsInfinity(a[i])) return false;
                }
                return true;
            }
        }

        /// <summary>True when the matrix holds something that looks like a real view/projection (not all zero/identity garbage).</summary>
        public bool LooksValid
        {
            get
            {
                if (!IsFinite) return false;
                double sum = 0;
                sum += Math.Abs(M0) + Math.Abs(M1) + Math.Abs(M2) + Math.Abs(M3);
                sum += Math.Abs(M4) + Math.Abs(M5) + Math.Abs(M6) + Math.Abs(M7);
                sum += Math.Abs(M8) + Math.Abs(M9) + Math.Abs(M10) + Math.Abs(M11);
                sum += Math.Abs(M12) + Math.Abs(M13) + Math.Abs(M14) + Math.Abs(M15);
                // A view matrix has translation; a projection matrix has M15 == 1 and M11 != 0.
                double scale = Math.Abs(M0) + Math.Abs(M5) + Math.Abs(M10) + Math.Abs(M15) + Math.Abs(M12) + Math.Abs(M13) + Math.Abs(M14);
                return sum > 1e-6 && scale > 1e-6 && sum < 1e12;
            }
        }

        public static Mat4 FromArray(float[] a, int offset)
        {
            Mat4 m = new Mat4();
            m.M0 = a[offset]; m.M1 = a[offset + 1]; m.M2 = a[offset + 2]; m.M3 = a[offset + 3];
            m.M4 = a[offset + 4]; m.M5 = a[offset + 5]; m.M6 = a[offset + 6]; m.M7 = a[offset + 7];
            m.M8 = a[offset + 8]; m.M9 = a[offset + 9]; m.M10 = a[offset + 10]; m.M11 = a[offset + 11];
            m.M12 = a[offset + 12]; m.M13 = a[offset + 13]; m.M14 = a[offset + 14]; m.M15 = a[offset + 15];
            return m;
        }

        // Row-vector transform: out = v * M.
        public Vec3 Transform(Vec3 v)
        {
            return new Vec3(
                v.X * M0 + v.Y * M4 + v.Z * M8 + M12,
                v.X * M1 + v.Y * M5 + v.Z * M9 + M13,
                v.X * M2 + v.Y * M6 + v.Z * M10 + M14);
        }

        public void Transform4(Vec3 v, float w, out float x, out float y, out float z, out float ow)
        {
            x = v.X * M0 + v.Y * M4 + v.Z * M8 + w * M12;
            y = v.X * M1 + v.Y * M5 + v.Z * M9 + w * M13;
            z = v.X * M2 + v.Y * M6 + v.Z * M10 + w * M14;
            ow = v.X * M3 + v.Y * M7 + v.Z * M11 + w * M15;
        }
    }

    public struct Viewport
    {
        public int X, Y, Width, Height;
        public float MinZ, MaxZ;

        public bool LooksValid
        {
            get
            {
                return Width >= 160 && Width <= 16384 && Height >= 120 && Height <= 16384
                    && X >= -64 && Y >= -64 && X < 16384 && Y < 16384
                    && !float.IsNaN(MinZ) && !float.IsNaN(MaxZ) && MaxZ > MinZ;
            }
        }
    }

    /// <summary>Replicates XMVector3Project(x, 0, 0, w, h, 0, 1, proj, view, identity) from DirectXMath.</summary>
    public static class W2S
    {
        public static bool Project(Vec3 world, Mat4 view, Mat4 proj, Viewport vp, out float sx, out float sy, out float sz)
        {
            sx = sy = sz = 0f;
            float wx, wy, wz, ww;
            // world (w=1) * view, then * projection
            float vx = world.X * view.M0 + world.Y * view.M4 + world.Z * view.M8 + view.M12;
            float vy = world.X * view.M1 + world.Y * view.M5 + world.Z * view.M9 + view.M13;
            float vz = world.X * view.M2 + world.Y * view.M6 + world.Z * view.M10 + view.M14;
            float vw = world.X * view.M3 + world.Y * view.M7 + world.Z * view.M11 + view.M15;

            wx = vx * proj.M0 + vy * proj.M4 + vz * proj.M8 + vw * proj.M12;
            wy = vx * proj.M1 + vy * proj.M5 + vz * proj.M9 + vw * proj.M13;
            wz = vx * proj.M2 + vy * proj.M6 + vz * proj.M10 + vw * proj.M14;
            ww = vx * proj.M3 + vy * proj.M7 + vz * proj.M11 + vw * proj.M15;

            if (float.IsNaN(ww) || float.IsInfinity(ww) || ww <= 1e-6f) return false;
            float inv = 1f / ww;
            float nx = wx * inv;
            float ny = wy * inv;
            float nz = wz * inv;
            if (float.IsNaN(nx) || float.IsNaN(ny) || float.IsNaN(nz) || float.IsInfinity(nx) || float.IsInfinity(ny) || float.IsInfinity(nz)) return false;

            sx = vp.X + (nx + 1f) * 0.5f * vp.Width;
            sy = vp.Y + (1f - ny) * 0.5f * vp.Height;
            sz = nz * (vp.MaxZ - vp.MinZ) + vp.MinZ;
            return nz <= 1f;
        }

        /// <summary>Matrix helpers used by self-test / demo mode.</summary>
        public static Mat4 LookAtRh(Vec3 eye, Vec3 target, Vec3 up)
        {
            Vec3 zaxis = Normalize(target - eye);
            Vec3 xaxis = Normalize(Cross(up, zaxis));
            Vec3 yaxis = Cross(zaxis, xaxis);
            Mat4 m = new Mat4();
            m.M0 = xaxis.X; m.M1 = yaxis.X; m.M2 = zaxis.X; m.M3 = 0f;
            m.M4 = xaxis.Y; m.M5 = yaxis.Y; m.M6 = zaxis.Y; m.M7 = 0f;
            m.M8 = xaxis.Z; m.M9 = yaxis.Z; m.M10 = zaxis.Z; m.M11 = 0f;
            m.M12 = -Dot(xaxis, eye); m.M13 = -Dot(yaxis, eye); m.M14 = -Dot(zaxis, eye); m.M15 = 1f;
            return m;
        }

        public static Mat4 PerspectiveFovLh(float fovY, float aspect, float zn, float zf)
        {
            float h = (float)Math.Tan(fovY * 0.5f);
            float w = h / aspect;
            Mat4 m = new Mat4();
            m.M0 = 1f / w; m.M5 = 1f / h; m.M10 = zf / (zf - zn); m.M11 = 1f;
            m.M14 = -zn * zf / (zf - zn); m.M15 = 0f;
            return m;
        }

        public static Vec3 Cross(Vec3 a, Vec3 b)
        {
            return new Vec3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }

        public static float Dot(Vec3 a, Vec3 b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }

        public static Vec3 Normalize(Vec3 v)
        {
            float len = v.Length();
            if (len < 1e-9f) return new Vec3(0, 0, 0);
            return v * (1f / len);
        }
    }
}
