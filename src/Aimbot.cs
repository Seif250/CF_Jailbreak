using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CFESP
{
    /// <summary>
    /// Frame-time independent aim movement smoother. The controller works in mouse-pixel units per
    /// 1/60 s frame: desired velocity comes from the crosshair error and aim_smooth, then actual
    /// velocity is accelerated or braked toward it instead of jumping to it in one frame. That gives
    /// a soft start when the key is pressed and a firm stop near the target while staying stable
    /// across 30/60/120+ FPS. Pure math so the self-test can exercise it without SendInput.
    /// </summary>
    internal sealed class AimDamper
    {
        public const double DeadzonePx = 1.5;
        private const double MaxStepPerFrame = 60.0; // px per 1/60 s
        private const double AccelPerFrame2 = 4.0;   // velocity change per 1/60 s frame
        private const double BrakePerFrame2 = 8.0;   // stronger deceleration when slowing down
        private const double ReverseDamp = 0.2;      // kill overshoot when the error flips direction

        private double _vx, _vy;     // px per 1/60 s
        private double _fracX, _fracY;

        public double SpeedPxPerSec { get { return Math.Sqrt(_vx * _vx + _vy * _vy) * 60.0; } }

        public void Reset()
        {
            _vx = 0; _vy = 0;
            _fracX = 0; _fracY = 0;
        }

        /// <summary>
        /// Advances one frame. errX/errY = target screen position minus crosshair centre (client px).
        /// Returns whole mouse pixels to send; fractional pixels are kept for the next frame.
        /// </summary>
        public void Step(double errX, double errY, int smooth, bool combat, double dtSec, out int dx, out int dy)
        {
            dx = 0; dy = 0;
            if (dtSec <= 0.0 || double.IsNaN(errX) || double.IsNaN(errY)) return;
            if (dtSec > 1.0 / 30.0) dtSec = 1.0 / 30.0; // a lag spike must never whip the mouse
            double dtFrames = dtSec * 60.0;              // 1.0 at 60 fps

            double err = Math.Sqrt(errX * errX + errY * errY);
            if (err < DeadzonePx)
            {
                Reset();
                return;
            }

            double gain = 1.0 / (Math.Max(1, smooth) + 1.0);
            if (combat) gain = Math.Min(0.9, gain * 2.0);
            double desX = errX * gain;
            double desY = errY * gain;
            double desMag = Math.Sqrt(desX * desX + desY * desY);
            if (desMag > MaxStepPerFrame)
            {
                double s = MaxStepPerFrame / desMag;
                desX *= s; desY *= s;
                desMag = MaxStepPerFrame;
            }

            // If the target error has flipped relative to our motion (overshoot), shed the old
            // velocity quickly so we settle on the target instead of ringing around it.
            if (_vx * desX + _vy * desY < 0.0)
            {
                _vx *= ReverseDamp;
                _vy *= ReverseDamp;
            }

            double curMag = Math.Sqrt(_vx * _vx + _vy * _vy);
            double maxDv = (desMag < curMag ? BrakePerFrame2 : AccelPerFrame2) * dtFrames;
            double dvx = desX - _vx;
            double dvy = desY - _vy;
            double dvMag = Math.Sqrt(dvx * dvx + dvy * dvy);
            if (dvMag > maxDv && dvMag > 0.0)
            {
                double s = maxDv / dvMag;
                dvx *= s; dvy *= s;
            }
            _vx += dvx;
            _vy += dvy;

            double sp = Math.Sqrt(_vx * _vx + _vy * _vy);
            if (sp > MaxStepPerFrame && sp > 0.0)
            {
                double s = MaxStepPerFrame / sp;
                _vx *= s; _vy *= s;
            }

            _fracX += _vx * dtFrames;
            _fracY += _vy * dtFrames;
            int ix = (int)Math.Round(_fracX);
            int iy = (int)Math.Round(_fracY);
            _fracX -= ix;
            _fracY -= iy;
            dx = ix;
            dy = iy;
        }
    }

    /// <summary>
    /// Input-based reload gate: a reload key press pauses downward recoil compensation for a short
    /// while, so the mouse is not dragged down while reloading (the game gives us no verified ammo
    /// offset). Holding the key keeps the pause alive; releasing lets the timer expire.
    /// </summary>
    internal sealed class ReloadGate
    {
        private bool _wasDown;
        private long _untilMs;

        public void Reset()
        {
            _wasDown = false;
            _untilMs = 0;
        }

        public bool Update(bool keyDown, int pauseMs, long nowMs)
        {
            if (pauseMs <= 0)
            {
                _wasDown = keyDown;
                _untilMs = 0;
                return false;
            }
            if (keyDown)
            {
                if (!_wasDown) _untilMs = nowMs + pauseMs;
                else if (_untilMs < nowMs + 120) _untilMs = nowMs + 120;
                _wasDown = true;
                return true;
            }
            _wasDown = false;
            if (nowMs < _untilMs) return true;
            _untilMs = 0;
            return false;
        }
    }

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

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly AimDamper Aim = new AimDamper();
        private static readonly ReloadGate Reload = new ReloadGate();

        private static int _targetCid;
        private static long _lastUpdateMs = -1;
        private static long _lastRecoilTickMs = -1;
        private static long _lastCombatTickMs = -1;
        private static double _recoilAcc;
        private static double _combatAcc;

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
            Aim.Reset();
            _targetCid = 0;
            TargetCid = 0;
        }

        private static void ResetCombatPull()
        {
            _combatAcc = 0;
            _lastCombatTickMs = -1;
        }

        private static void ResetTransient()
        {
            ResetAim();
            _recoilAcc = 0;
            _lastRecoilTickMs = -1;
            ResetCombatPull();
            Reload.Reset();
        }

        /// <summary>Called once per rendered frame while the game client is in the foreground.</summary>
        public static void Update(Snapshot s, Config cfg, int width, int height)
        {
            if (s == null || !s.InGame || !s.DrawPrimValid || s.Players == null) return;
            if (width < 8 || height < 8) return;

            long nowMs = Clock.ElapsedMilliseconds;
            if (_lastUpdateMs >= 0 && nowMs - _lastUpdateMs > 250)
                ResetTransient(); // alt-tab / focus gap: never lurch the mouse on return
            double dt = _lastUpdateMs < 0 ? (1.0 / 60.0) : (nowMs - _lastUpdateMs) / 1000.0;
            if (dt <= 0.0) dt = 1.0 / 60.0;
            if (dt > 0.05) dt = 1.0 / 30.0;
            _lastUpdateMs = nowMs;

            if (!s.LocalAlive)
            {
                ResetTransient();
                return;
            }

            // Reload key (default R) pauses downward pull until the reload animation is likely over.
            bool reloading = Reload.Update(cfg.AimReloadKey > 0 && Down(cfg.AimReloadKey), cfg.AimReloadPauseMs, nowMs);

            // --- recoil compensation: 0 = off, 1 = light (gentle downward nudge while firing)
            if (cfg.RecoilMode == 1 && !reloading) DoLightRecoil(nowMs);
            else { _recoilAcc = 0; _lastRecoilTickMs = -1; }

            // --- aimbot
            if (!cfg.AimEnabled || !Down(cfg.AimKey))
            {
                ResetAim();
                ResetCombatPull();
                return;
            }

            // Drop stale snapshots instead of pulling toward an old screen position.
            int rawAge = unchecked(Environment.TickCount - (int)s.Time);
            if (rawAge < 0) rawAge = 0;
            if (rawAge > 400)
            {
                ResetAim();
                ResetCombatPull();
                return;
            }
            int leadMs = rawAge < cfg.AimLeadMs ? rawAge : cfg.AimLeadMs;
            float leadSec = (leadMs / 1000f) * cfg.AimLeadScale;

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
            float targetT = cfg.AimTarget == 1 ? 0.68f : 0.93f; // chest or head centre along feet->top

            for (int i = 0; i < s.Players.Count; i++)
            {
                PlayerSnap p = s.Players[i];
                // Only living enemies can be targeted: never teammates, never dead players.
                if (!p.IsEnemy || p.IsAlly || p.Health <= 0) continue;

                // Lead the target along its smoothed velocity for the snapshot age, scaled/capped
                // by aim_lead_ms and aim_lead_scale so lag can be tuned without touching the code.
                Vec3 lead = p.Velocity * leadSec;
                Vec3 foot = p.Foot + lead;
                Vec3 head = p.Head + lead;

                Vec3 world = new Vec3(
                    foot.X + (head.X - foot.X) * targetT,
                    foot.Y + (head.Y - foot.Y) * targetT,
                    foot.Z + (head.Z - foot.Z) * targetT);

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
                ResetCombatPull();
                return;
            }
            if (bestCid != _targetCid) Aim.Reset(); // clean switch to the nearer enemy
            _targetCid = bestCid;
            TargetCid = bestCid;

            float ddx = bestX - cx;
            float ddy = bestY - cy;

            // While firing with recoil Light the aim ramps twice as hard (but still smoothed) so the
            // crosshair stays glued to the target as the weapon kicks, and an extra downward pull is
            // added below. Reloading disables both the boost and the extra pull.
            bool combat = cfg.RecoilMode == 1 && !reloading && Down(VK_LBUTTON);
            int ix, iy;
            Aim.Step(ddx, ddy, cfg.AimSmooth, combat, dt, out ix, out iy);
            if (ix != 0 || iy != 0)
            {
                Move(ix, iy);
                AimTicks++;
            }

            // Combined recoil + aim assist: keep the gentle extra downward pull active the whole
            // time the aim key and fire are held on a target (independent of whether the damper
            // happened to emit a pixel this frame). Reset the moment the target or fire is lost.
            if (combat) DoCombatPull(nowMs);
            else ResetCombatPull();
        }

        private static void DoLightRecoil(long nowMs)
        {
            if (!Down(VK_LBUTTON))
            {
                _recoilAcc = 0;
                _lastRecoilTickMs = -1;
                return;
            }
            double dt = _lastRecoilTickMs < 0 ? 0.016 : (nowMs - _lastRecoilTickMs) / 1000.0;
            _lastRecoilTickMs = nowMs;
            if (dt <= 0.0 || dt > 0.1) dt = 0.016;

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

        private static void DoCombatPull(long nowMs)
        {
            double dt = _lastCombatTickMs < 0 ? 0.016 : (nowMs - _lastCombatTickMs) / 1000.0;
            _lastCombatTickMs = nowMs;
            if (dt <= 0.0 || dt > 0.1) dt = 0.016;
            _combatAcc += 20.0 * dt; // ~20 px/s extra downward counter-pull on top of Light recoil
            int dy = (int)Math.Floor(_combatAcc);
            if (dy > 0)
            {
                _combatAcc -= dy;
                Move(0, dy);
                CombatPullTicks++;
            }
        }

        public static void ResetState()
        {
            ResetTransient();
            _lastUpdateMs = -1;
        }
    }
}
