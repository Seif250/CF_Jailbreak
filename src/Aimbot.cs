using System;
using System.Runtime.InteropServices;

namespace CFESP
{
    /// <summary>
    /// External mouse-based aim assistance + recoil compensation. It only reads the snapshots the
    /// reader already produces and nudges the mouse with SendInput; it never writes game memory and
    /// only runs while the game window is the foreground window (the overlay calls Update only then).
    /// </summary>
    internal static class Aimbot
    {
        private const uint INPUT_MOUSE = 0;
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const int VK_LBUTTON = 0x01;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;
            public MOUSEINPUT mi;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, ref INPUT pInputs, int cbSize);

        private static double _fracX, _fracY;
        private static int _targetCid;
        private static double _recoilAcc;
        private static int _lastRecoilTick;
        private static double _combatAcc;
        private static int _lastCombatTick;

        // Diagnostic counters exposed to the status panel.
        public static int TargetCid;
        public static long AimTicks;
        public static long RecoilTicks;
        public static long CombatPullTicks;
        public static int LastMoveX, LastMoveY;

        private static bool Down(int vk)
        {
            return vk > 0 && (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private static void Move(int dx, int dy)
        {
            if (dx == 0 && dy == 0) return;
            INPUT inp = new INPUT();
            inp.type = INPUT_MOUSE;
            inp.mi.dx = dx;
            inp.mi.dy = dy;
            inp.mi.dwFlags = MOUSEEVENTF_MOVE;
            try
            {
                SendInput(1, ref inp, Marshal.SizeOf(typeof(INPUT)));
                LastMoveX = dx;
                LastMoveY = dy;
            }
            catch { }
        }

        private static void ResetAim()
        {
            _fracX = 0; _fracY = 0;
            _targetCid = 0;
            TargetCid = 0;
        }

        /// <summary>Called once per rendered frame while the game client is in the foreground.</summary>
        public static void Update(Snapshot s, Config cfg, int width, int height)
        {
            if (s == null || !s.InGame || !s.DrawPrimValid || s.Players == null) return;
            if (width < 8 || height < 8) return;
            if (!s.LocalAlive)
            {
                ResetAim();
                _recoilAcc = 0;
                _lastRecoilTick = 0;
                return;
            }

            // --- recoil compensation: 0 = off, 1 = light (gentle downward nudge while firing)
            if (cfg.RecoilMode == 1) DoLightRecoil();
            else { _recoilAcc = 0; _lastRecoilTick = 0; }

            // --- aimbot
            if (!cfg.AimEnabled || !Down(cfg.AimKey))
            {
                ResetAim();
                return;
            }

            // Same viewport mapping as Renderer: render viewport -> overlay client, isotropic.
            float sx = (s.Vp.Width > 0) ? (float)width / s.Vp.Width : 1f;
            float sy = (s.Vp.Height > 0) ? (float)height / s.Vp.Height : 1f;
            float sc = Math.Min(sx, sy);
            if (sc <= 0f || float.IsNaN(sc) || float.IsInfinity(sc)) sc = 1f;
            float ox = (width - s.Vp.Width * sc) * 0.5f;
            float oy = (height - s.Vp.Height * sc) * 0.5f;

            float cx = width * 0.5f;
            float cy = height * 0.5f;
            float radius = Math.Max(4f, (float)cfg.FovSize);
            float radius2 = radius * radius;

            // Pick the enemy closest to the crosshair centre among ALL living enemies inside the
            // FOV circle (whether there are 2, 5 or more in the circle). Re-evaluated every frame
            // so if a nearer enemy enters the circle the aim switches to them immediately.
            int bestCid = 0;
            float bestD2 = float.MaxValue;
            float bestX = 0f, bestY = 0f;

            for (int i = 0; i < s.Players.Count; i++)
            {
                PlayerSnap p = s.Players[i];
                // Only living enemies can be targeted: never teammates, never dead players.
                if (!p.IsEnemy || p.IsAlly || p.Health <= 0) continue;

                // Lead the target by the snapshot's age along its measured velocity so aim
                // stays on moving enemies between kernel reads.
                int ageMs = unchecked(Environment.TickCount - (int)s.Time);
                if (ageMs < 0) ageMs = 0;
                if (ageMs > 70) ageMs = 70;
                Vec3 lead = p.Velocity * (ageMs / 1000f);
                Vec3 foot = p.Foot + lead;
                Vec3 head = p.Head + lead;

                // p.Head is the top of the head. Aim at the head centre (93% of height) or the
                // chest (68% of height) measured from the feet.
                float t = cfg.AimTarget == 1 ? 0.68f : 0.93f;
                Vec3 world = new Vec3(
                    foot.X + (head.X - foot.X) * t,
                    foot.Y + (head.Y - foot.Y) * t,
                    foot.Z + (head.Z - foot.Z) * t);

                float px, py, pz;
                if (!W2S.Project(world, s.View, s.Proj, s.Vp, out px, out py, out pz)) continue;
                float x = px * sc + ox;
                float y = py * sc + oy;
                if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y)) continue;

                float dx = x - cx;
                float dy = y - cy;
                float d2 = dx * dx + dy * dy;
                if (d2 > radius2) continue;

                if (d2 < bestD2) { bestD2 = d2; bestCid = p.ClientId; bestX = x; bestY = y; }
            }

            if (bestCid == 0)
            {
                ResetAim();
                return;
            }
            if (bestCid != _targetCid) { _fracX = 0; _fracY = 0; } // clean switch to the nearer enemy
            int cid = bestCid;
            float tx = bestX;
            float ty = bestY;
            _targetCid = cid;
            TargetCid = cid;

            float ddx = tx - cx;
            float ddy = ty - cy;
            float dist = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
            if (dist < 1.5f)
            {
                _fracX = 0; _fracY = 0;
                return;
            }

            // Smoothing: gain = 1 / (smooth + 1); capped per frame so high game sensitivity doesn't whip.
            // While firing with recoil Light, the aim snaps 2.4x harder so the crosshair stays glued
            // to the target as the weapon kicks, and an extra downward pull is added below.
            float gain = 1f / (Math.Max(1, cfg.AimSmooth) + 1f);
            bool combat = cfg.RecoilMode == 1 && Down(VK_LBUTTON);
            if (combat) gain = Math.Min(0.9f, gain * 2.4f);
            float mx = ddx * gain;
            float my = ddy * gain;
            const float maxStep = 60f;
            if (mx > maxStep) mx = maxStep;
            if (mx < -maxStep) mx = -maxStep;
            if (my > maxStep) my = maxStep;
            if (my < -maxStep) my = -maxStep;

            _fracX += mx;
            _fracY += my;
            int ix = (int)Math.Round(_fracX);
            int iy = (int)Math.Round(_fracY);
            if (ix == 0 && iy == 0) return;
            _fracX -= ix;
            _fracY -= iy;
            Move(ix, iy);
            AimTicks++;

            // Combined recoil + aim assist: while the aim key and fire are both held with recoil
            // Light, pull the mouse down a little extra on top of the light spray compensation so
            // the spray stays on the target.
            if (combat)
            {
                int now = Environment.TickCount;
                double dt = _lastCombatTick == 0 ? 0.016 : (now - _lastCombatTick) / 1000.0;
                _lastCombatTick = now;
                if (dt <= 0 || dt > 0.1) dt = 0.016;
                _combatAcc += 20.0 * dt; // ~20 px/s extra downward counter-pull
                int cdy = (int)Math.Floor(_combatAcc);
                if (cdy > 0)
                {
                    _combatAcc -= cdy;
                    Move(0, cdy);
                    CombatPullTicks++;
                }
            }
            else
            {
                _combatAcc = 0;
                _lastCombatTick = 0;
            }
        }

        private static void DoLightRecoil()
        {
            if (!Down(VK_LBUTTON))
            {
                _recoilAcc = 0;
                _lastRecoilTick = 0;
                return;
            }
            int now = Environment.TickCount;
            double dt = _lastRecoilTick == 0 ? 0.016 : (now - _lastRecoilTick) / 1000.0;
            _lastRecoilTick = now;
            if (dt <= 0 || dt > 0.1) dt = 0.016;

            // Light mode: only ~12 px/s downward while firing (no tuning needed; keep it subtle).
            const double pxPerSec = 12.0;
            _recoilAcc += pxPerSec * dt;
            int dy = (int)Math.Floor(_recoilAcc);
            if (dy > 0)
            {
                _recoilAcc -= dy;
                Move(0, dy);
                RecoilTicks++;
            }
        }

        public static void ResetState()
        {
            ResetAim();
            _recoilAcc = 0;
            _lastRecoilTick = 0;
            _combatAcc = 0;
            _lastCombatTick = 0;
        }
    }
}
