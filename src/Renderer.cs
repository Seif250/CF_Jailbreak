using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace CFESP
{
    /// <summary>Draws the ESP onto a transparent overlay surface (coordinates = game client pixels).</summary>
    public static class Renderer
    {
        private static readonly Font NameFont = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
        private static readonly Font DistFont = new Font("Segoe UI", 8f, FontStyle.Regular, GraphicsUnit.Point);
        private static readonly Font StatusFont = new Font("Consolas", 9f, FontStyle.Regular, GraphicsUnit.Point);
        private static readonly Font StatusBold = new Font("Consolas", 9f, FontStyle.Bold, GraphicsUnit.Point);

        private static readonly int[] BoneA = { 1, 3, 4, 5, 4, 7, 8, 9, 4, 14, 15, 16, 1, 21, 22, 1, 25, 26 };
        private static readonly int[] BoneB = { 3, 4, 5, 6, 7, 8, 9, 10, 14, 15, 16, 17, 21, 22, 23, 25, 26, 27 };

        public static Color C(int rgb, int alpha)
        {
            return Color.FromArgb(alpha, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        }

        private static Color HealthColor(float pct)
        {
            int r, g;
            if (pct > 0.5f) { float t = (pct - 0.5f) / 0.5f; r = (int)(255 * (1 - t)); g = 255; }
            else { float t = pct / 0.5f; r = 255; g = (int)(255 * t); }
            return Color.FromArgb(255, r, g, 0);
        }

        public static void Draw(Graphics g, int width, int height, Snapshot s, Config cfg, bool demo, string statusLine, string extraLine)
        {
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            if (s == null) s = new Snapshot();

            if (s.InGame && s.DrawPrimValid)
            {
                float sx = (s.Vp.Width > 0) ? (float)width / s.Vp.Width : 1f;
                float sy = (s.Vp.Height > 0) ? (float)height / s.Vp.Height : 1f;
                // Keep pixel scaling isotropic if the client aspect differs from the render viewport.
                float sc = Math.Min(sx, sy);
                if (sc <= 0f || float.IsNaN(sc) || float.IsInfinity(sc)) sc = 1f;
                float ox = (width - s.Vp.Width * sc) * 0.5f;
                float oy = (height - s.Vp.Height * sc) * 0.5f;

                if (cfg.DrawFov) DrawFov(g, width, height, cfg);

                if (cfg.Master)
                {
                    for (int i = 0; i < s.Players.Count; i++)
                    {
                        DrawPlayer(g, width, height, s, s.Players[i], cfg, sc, ox, oy);
                    }
                    if (cfg.Radar) DrawRadar(g, width, height, s, cfg);
                }
            }
            else if (demo && cfg.DrawFov)
            {
                DrawFov(g, width, height, cfg);
            }

            // Status panel is opt-in (F11) for real games; in demo mode it is always shown as a legend.
            if (cfg.ShowStatus || demo)
            {
                DrawStatus(g, cfg, statusLine, extraLine, s, demo);
            }
        }

        private static void DrawFov(Graphics g, int width, int height, Config cfg)
        {
            float r = Math.Max(4f, (float)cfg.FovSize);
            float cx = width * 0.5f;
            float cy = height * 0.5f;
            // Thin dark outline keeps the circle readable on bright scenes.
            using (Pen shadow = new Pen(Color.FromArgb(110, 0, 0, 0), 3.2f))
            {
                g.DrawEllipse(shadow, cx - r, cy - r, r * 2f, r * 2f);
            }
            using (Pen pen = new Pen(C(cfg.FovColor, 225), 1.6f))
            {
                g.DrawEllipse(pen, cx - r, cy - r, r * 2f, r * 2f);
            }
            // Small centre dot / tick marks around the crosshair position.
            using (SolidBrush dot = new SolidBrush(C(cfg.FovColor, 235)))
            {
                g.FillEllipse(dot, cx - 2f, cy - 2f, 4f, 4f);
            }
            using (Pen tick = new Pen(C(cfg.FovColor, 180), 1.4f))
            {
                g.DrawLine(tick, cx - 8f, cy, cx - 4f, cy);
                g.DrawLine(tick, cx + 4f, cy, cx + 8f, cy);
                g.DrawLine(tick, cx, cy - 8f, cx, cy - 4f);
                g.DrawLine(tick, cx, cy + 4f, cx, cy + 8f);
            }
        }

        private static bool Project(Snapshot s, Vec3 world, float sc, float ox, float oy, out float x, out float y)
        {
            x = y = 0f;
            float px, py, pz;
            if (!W2S.Project(world, s.View, s.Proj, s.Vp, out px, out py, out pz)) return false;
            x = px * sc + ox;
            y = py * sc + oy;
            return !(float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y));
        }

        private static void DrawPlayer(Graphics g, int width, int height, Snapshot s, PlayerSnap p, Config cfg, float sc, float ox, float oy)
        {
            // Only living enemies are ever drawn; teammates and dead players get nothing (no box,
            // no skeleton, no name, no marker).
            if (p.Health <= 0 || !p.IsEnemy || p.IsAlly) return;
            if (cfg.MaxDistance > 0f && p.Distance > 0f && p.Distance > cfg.MaxDistance) return;

            float hx, hy, fx, fy;
            if (!Project(s, p.Head, sc, ox, oy, out hx, out hy)) return;
            if (!Project(s, p.Foot, sc, ox, oy, out fx, out fy)) return;

            // Tight, natural box around the projected head-top and feet.
            float span = Math.Abs(fy - hy);
            if (span < 3f) return;
            float boxH = span * 1.06f;
            if (boxH > height * 4f) return;
            float boxW = boxH * 0.46f;
            float boxCx = (hx + fx) * 0.5f;
            float x = boxCx - boxW * 0.5f;
            float y = Math.Min(hy, fy) - boxH * 0.03f;
            if (x > width + 200f || x + boxW < -200f || y > height + 200f || y + boxH < -200f) return;

            int rgb = cfg.EnemyColor;
            Color col = C(rgb, 255);

            float scaleFactor = 1.25f - (p.Distance / 90f);
            if (scaleFactor < 0.72f) scaleFactor = 0.72f;
            if (scaleFactor > 1.1f) scaleFactor = 1.1f;
            float thick = Math.Max(1f, cfg.BoxThickness * scaleFactor);

            if (cfg.Tracelines)
            {
                float bottomX = width * 0.5f;
                float bottomY = height - 1f;
                using (Pen pen = new Pen(C(cfg.LineColor, 170), 1.1f))
                {
                    g.DrawLine(pen, bottomX, bottomY, x + boxW * 0.5f, y + boxH * 0.5f);
                }
            }

            if (cfg.Boxes)
            {
                using (Pen pen = new Pen(col, thick))
                {
                    if (cfg.BoxStyle == 1)
                    {
                        float lw = boxW * 0.30f;
                        float lh = boxH * 0.30f;
                        if (lw < 2f) lw = Math.Min(2f, boxW * 0.5f);
                        if (lh < 2f) lh = Math.Min(2f, boxH * 0.5f);
                        // top-left
                        g.DrawLine(pen, x, y, x + lw, y); g.DrawLine(pen, x, y, x, y + lh);
                        // top-right
                        g.DrawLine(pen, x + boxW, y, x + boxW - lw, y); g.DrawLine(pen, x + boxW, y, x + boxW, y + lh);
                        // bottom-left
                        g.DrawLine(pen, x, y + boxH, x + lw, y + boxH); g.DrawLine(pen, x, y + boxH, x, y + boxH - lh);
                        // bottom-right
                        g.DrawLine(pen, x + boxW, y + boxH, x + boxW - lw, y + boxH); g.DrawLine(pen, x + boxW, y + boxH, x + boxW, y + boxH - lh);
                    }
                    else
                    {
                        if (cfg.BoxStyle == 2)
                        {
                            using (SolidBrush fill = new SolidBrush(C(rgb, 60)))
                            {
                                g.FillRectangle(fill, x, y, boxW, boxH);
                            }
                        }
                        g.DrawRectangle(pen, x, y, boxW, boxH);
                    }
                }
            }

            if (cfg.Health)
            {
                float pct = p.Health / 100f;
                if (pct < 0f) pct = 0f;
                if (pct > 1f) pct = 1f;
                float bw = 3.5f;
                float bx = x - bw - 3f;
                float bh = boxH * pct;
                float by = y + boxH - bh;
                using (SolidBrush bg = new SolidBrush(Color.FromArgb(140, 30, 30, 30)))
                {
                    g.FillRectangle(bg, bx, y, bw, boxH);
                }
                using (SolidBrush fg = new SolidBrush(HealthColor(pct)))
                {
                    g.FillRectangle(fg, bx, by, bw, bh);
                }
                using (Pen outline = new Pen(Color.FromArgb(200, 255, 255, 255), 1f))
                {
                    g.DrawRectangle(outline, bx, y, bw, boxH);
                }
            }

            if (cfg.Names && !string.IsNullOrEmpty(p.Name))
            {
                float tw = g.MeasureString(p.Name, NameFont).Width;
                float tx = x + (boxW - tw) * 0.5f;
                float ty = y - NameFont.GetHeight(g) - 2f;
                using (SolidBrush shadow = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))
                using (SolidBrush brush = new SolidBrush(C(cfg.NameColor, 255)))
                {
                    g.DrawString(p.Name, NameFont, shadow, tx + 1f, ty + 1f);
                    g.DrawString(p.Name, NameFont, brush, tx, ty);
                }
            }

            if (cfg.Distance && p.Distance > 0f)
            {
                string txt = p.Distance.ToString("0.0") + " m";
                float tw = g.MeasureString(txt, DistFont).Width;
                float tx = x + (boxW - tw) * 0.5f;
                float ty = y + boxH + 2f;
                using (SolidBrush shadow = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))
                using (SolidBrush brush = new SolidBrush(C(cfg.NameColor, 235)))
                {
                    g.DrawString(txt, DistFont, shadow, tx + 1f, ty + 1f);
                    g.DrawString(txt, DistFont, brush, tx, ty);
                }
            }

            if (cfg.HeadMarker)
            {
                // Head centre = 93% of the body height from the feet (the box top is head top).
                float mhx = fx + (hx - fx) * 0.93f;
                float mhy = fy + (hy - fy) * 0.93f;
                using (SolidBrush brush = new SolidBrush(C(cfg.HeadColor, 255)))
                {
                    g.FillEllipse(brush, mhx - 2.2f, mhy - 2.2f, 4.4f, 4.4f);
                }
            }

            if (cfg.Skeleton)
            {
                using (Pen pen = new Pen(col, 1.35f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    if (p.HasBones && p.Bones != null)
                    {
                        for (int i = 0; i < BoneA.Length; i++)
                        {
                            int ia = IndexOfBone(BoneA[i]);
                            int ib = IndexOfBone(BoneB[i]);
                            if (ia < 0 || ib < 0 || ia >= p.Bones.Length || ib >= p.Bones.Length) continue;
                            float ax, ay, bx2, by2;
                            if (!Project(s, p.Bones[ia], sc, ox, oy, out ax, out ay)) continue;
                            if (!Project(s, p.Bones[ib], sc, ox, oy, out bx2, out by2)) continue;
                            g.DrawLine(pen, ax, ay, bx2, by2);
                        }
                    }
                    else
                    {
                        DrawBodySkeleton(g, pen, s, p, sc, ox, oy);
                    }
                }
            }
        }

        // Stick skeleton built in world space from the enemy's foot and head-top, facing the camera.
        // Every joint is a real world point (foot + up*height + cameraRight*width) that goes through
        // the same world-to-screen projection as the ESP, so the figure stays glued to the body
        // at any distance and perspective. Limbs swing with the measured walking phase and the
        // body bobs while moving, so the skeleton animates with the character instead of sliding
        // as a rigid paper-doll.
        private static void DrawBodySkeleton(Graphics g, Pen pen, Snapshot s, PlayerSnap p, float sc, float ox, float oy)
        {
            Vec3 foot = p.Foot;
            float h = p.Head.Y - p.Foot.Y;
            if (h < 5f || h > 400f) return;

            // Camera right on the horizontal plane: perpendicular to the eye->player direction.
            // This is a billboard basis, so the skeleton always faces the camera and stays glued
            // to the body even far from screen centre.
            Vec3 right;
            if (s.HasEye && s.Eye.IsFinite)
            {
                float dx = foot.X - s.Eye.X, dz = foot.Z - s.Eye.Z;
                float dl = (float)Math.Sqrt(dx * dx + dz * dz);
                if (dl < 1e-3f || float.IsNaN(dl) || float.IsInfinity(dl)) right = new Vec3(1f, 0f, 0f);
                else right = new Vec3(dz / dl, 0f, -dx / dl);
            }
            else
            {
                right = new Vec3(s.View.M0, s.View.M4, s.View.M8);
                float rl = right.Length();
                if (rl < 1e-4f || float.IsNaN(rl) || float.IsInfinity(rl)) right = new Vec3(1f, 0f, 0f);
                else right = right * (1f / rl);
            }

            // Speed-driven walk cycle.
            float speed = p.Velocity.Length();
            float amp = speed / 190f;
            if (amp > 1f) amp = 1f;
            if (amp < 0.08f) amp = 0f;
            float phase = p.WalkPhase;
            float sw = (float)Math.Sin(phase) * amp;              // leg / arm swing
            float bob = Math.Abs((float)Math.Cos(phase)) * amp * 0.018f; // vertical bounce
            float idle = (float)Math.Sin(Environment.TickCount * 0.0019) * 0.006f * (1f - amp);
            float upShift = bob; // added to all height fractions

            // Joints: (height fraction from feet, sideways fraction of height).
            float cx, cy, topx, topy, botx, boty;
            if (!Joint(s, foot, right, h, 0.93f + upShift, idle, sc, ox, oy, out cx, out cy)) return;
            if (!Joint(s, foot, right, h, 1.00f + upShift, idle, sc, ox, oy, out topx, out topy)) return;
            if (!Joint(s, foot, right, h, 0.855f + upShift, idle, sc, ox, oy, out botx, out boty)) return;

            // Head circle: vertical radius from head-top/neck projection.
            float headR = Math.Max(1.5f, Math.Abs(topy - boty) * 0.46f);
            g.DrawEllipse(pen, cx - headR, cy - headR, headR * 2f, headR * 2f);

            float nx, ny;
            if (!Joint(s, foot, right, h, 0.855f + upShift, idle, sc, ox, oy, out nx, out ny)) return;
            float pelX, pelY;
            if (!Joint(s, foot, right, h, 0.52f + upShift, idle * 0.5f, sc, ox, oy, out pelX, out pelY)) return;

            // Spine (neck -> pelvis).
            g.DrawLine(pen, nx, ny, pelX, pelY);

            // Arms: opposite swing to the legs, elbows bend slightly with the stride.
            float armS = sw * 0.085f;
            float slx, sly, srx, sry, elx, ely, erx, ery, hlx, hly, hrx, hry;
            if (Joint(s, foot, right, h, 0.82f + upShift, -0.115f + idle, sc, ox, oy, out slx, out sly)
                && Joint(s, foot, right, h, 0.82f + upShift, 0.115f + idle, sc, ox, oy, out srx, out sry)
                && Joint(s, foot, right, h, 0.63f + upShift, -0.135f + armS + idle, sc, ox, oy, out elx, out ely)
                && Joint(s, foot, right, h, 0.63f + upShift, 0.135f + armS + idle, sc, ox, oy, out erx, out ery)
                && Joint(s, foot, right, h, 0.46f + upShift + Math.Abs(armS) * 0.35f, -0.115f + armS * 1.4f + idle, sc, ox, oy, out hlx, out hly)
                && Joint(s, foot, right, h, 0.46f + upShift + Math.Abs(armS) * 0.35f, 0.115f + armS * 1.4f + idle, sc, ox, oy, out hrx, out hry))
            {
                // Shoulder line through neck.
                g.DrawLine(pen, slx, sly, nx, ny);
                g.DrawLine(pen, nx, ny, srx, sry);
                g.DrawLine(pen, slx, sly, elx, ely);
                g.DrawLine(pen, elx, ely, hlx, hly);
                g.DrawLine(pen, srx, sry, erx, ery);
                g.DrawLine(pen, erx, ery, hrx, hry);
            }

            // Legs: alternate stride - one leg lifts/swings out while the other plants.
            float legS = sw * 0.075f;
            float lLift = Math.Max(0f, sw) * 0.055f;
            float rLift = Math.Max(0f, -sw) * 0.055f;
            float lhx, lhy, rhx, rhy, lkx, lky, rkx, rky, lfx, lfy, rfx, rfy;
            if (Joint(s, foot, right, h, 0.52f + upShift, -0.06f + idle * 0.5f, sc, ox, oy, out lhx, out lhy)
                && Joint(s, foot, right, h, 0.52f + upShift, 0.06f + idle * 0.5f, sc, ox, oy, out rhx, out rhy)
                && Joint(s, foot, right, h, 0.27f + upShift + lLift * 0.5f, -0.062f + legS + idle * 0.5f, sc, ox, oy, out lkx, out lky)
                && Joint(s, foot, right, h, 0.27f + upShift + rLift * 0.5f, 0.062f + legS + idle * 0.5f, sc, ox, oy, out rkx, out rky)
                && Joint(s, foot, right, h, 0.035f + upShift + lLift, -0.06f + legS * 1.5f, sc, ox, oy, out lfx, out lfy)
                && Joint(s, foot, right, h, 0.035f + upShift + rLift, 0.06f + legS * 1.5f, sc, ox, oy, out rfx, out rfy))
            {
                g.DrawLine(pen, lhx, lhy, rhx, rhy);
                g.DrawLine(pen, lhx, lhy, lkx, lky);
                g.DrawLine(pen, lkx, lky, lfx, lfy);
                g.DrawLine(pen, rhx, rhy, rkx, rky);
                g.DrawLine(pen, rkx, rky, rfx, rfy);
            }
        }

        private static bool Joint(Snapshot s, Vec3 foot, Vec3 right, float height, float upFrac, float sideFrac, float sc, float ox, float oy, out float x, out float y)
        {
            Vec3 w = new Vec3(
                foot.X + right.X * (sideFrac * height),
                foot.Y + upFrac * height,
                foot.Z + right.Z * (sideFrac * height));
            return Project(s, w, sc, ox, oy, out x, out y);
        }

        private static int IndexOfBone(int id)
        {
            for (int i = 0; i < Engine.BoneOrder.Length; i++)
            {
                if (Engine.BoneOrder[i] == id) return i;
            }
            return -1;
        }

        private static void DrawRadar(Graphics g, int width, int height, Snapshot s, Config cfg)
        {
            int size = cfg.RadarSize;
            float rx = width - size - 12f;
            float ry = height - size - 12f;
            if (rx < 0 || ry < 0) return;
            float cx = rx + size * 0.5f;
            float cy = ry + size * 0.5f;
            float half = size * 0.5f;
            float range = cfg.RadarRange;

            using (SolidBrush bg = new SolidBrush(Color.FromArgb(100, 0, 0, 0)))
            {
                g.FillRectangle(bg, rx, ry, size, size);
            }
            using (Pen border = new Pen(Color.FromArgb(170, 255, 255, 255), 1f))
            {
                g.DrawRectangle(border, rx, ry, size, size);
                g.DrawLine(border, cx, ry, cx, ry + size);
                g.DrawLine(border, rx, cy, rx + size, cy);
            }

            using (SolidBrush localBrush = new SolidBrush(Color.FromArgb(255, 255, 230, 80)))
            {
                g.FillEllipse(localBrush, cx - 3f, cy - 3f, 6f, 6f);
            }
            if (!s.LocalAbs.IsFinite) return;

            for (int i = 0; i < s.Players.Count; i++)
            {
                PlayerSnap p = s.Players[i];
                if (p.Health <= 0 || !p.IsEnemy) continue;
                // Ground plane is X/Z (Y is up in the game world).
                float dx = p.Abs.X - s.LocalAbs.X; // +X = right on the radar
                float dz = p.Abs.Z - s.LocalAbs.Z; // +Z = up on the radar
                float metres = (float)Math.Sqrt(dx * dx + dz * dz) * 0.0254f;
                if (metres > range) continue;
                float px = cx + (dx * 0.0254f / range) * half;
                float py = cy - (dz * 0.0254f / range) * half;
                using (SolidBrush dot = new SolidBrush(C(cfg.EnemyColor, 255)))
                {
                    g.FillEllipse(dot, px - 2.2f, py - 2.2f, 4.4f, 4.4f);
                }
            }
        }

        private static void DrawStatus(Graphics g, Config cfg, string statusLine, string extraLine, Snapshot s, bool demo)
        {
            List<string> lines = new List<string>();
            lines.Add(statusLine ?? "");
            string state = "";
            if (s != null && s.InGame) state = "in game";
            else if (s != null && s.Attached) state = "in menu / loading";
            if (state.Length > 0) lines.Add("state: " + state);
            if (s != null && s.InGame && s.DrawPrimValid)
            {
                lines.Add("entities: " + s.Players.Count + "   local id: " + s.LocalId + "   team: " + TeamName(s.LocalTeam));
                lines.Add("view: " + s.Vp.Width + "x" + s.Vp.Height + " @ " + s.Vp.X + "," + s.Vp.Y + (demo ? "   [DEMO DATA]" : ""));
            }
            lines.Add("F1 master  F2 box  F3 name  F4 hp  F5 dist  F6 line");
            lines.Add("F7 head  F8 bones  F9 fov-circle  F10 radar  F11 status  F12 save");
            lines.Add("ESP: " + Toggle(cfg.Master) + "  box " + Toggle(cfg.Boxes) + "  name " + Toggle(cfg.Names) + "  hp " + Toggle(cfg.Health)
                + "  dist " + Toggle(cfg.Distance) + "  line " + Toggle(cfg.Tracelines) + "  head " + Toggle(cfg.HeadMarker)
                + "  bones " + Toggle(cfg.Skeleton) + "  radar " + Toggle(cfg.Radar) + "  enemies only");
            lines.Add("AIM: " + Toggle(cfg.AimEnabled) + " key " + KeyName(cfg.AimKey) + " smooth " + cfg.AimSmooth
                + "  fov " + Toggle(cfg.DrawFov) + " " + cfg.FovSize + "px  recoil " + (cfg.RecoilMode == 1 ? "light" : "off"));
            if (!string.IsNullOrEmpty(extraLine)) lines.Add(extraLine);

            float y = 8f;
            using (SolidBrush shadow = new SolidBrush(Color.FromArgb(220, 0, 0, 0)))
            using (SolidBrush text = new SolidBrush(Color.FromArgb(235, 235, 235, 235)))
            using (SolidBrush accent = new SolidBrush(Color.FromArgb(255, 255, 210, 60)))
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    Font f = i == 0 ? StatusBold : StatusFont;
                    SolidBrush b = i == 0 ? accent : text;
                    // Soft dark strip behind each line keeps it readable over bright scenes.
                    SizeF sz = g.MeasureString(lines[i], f);
                    using (SolidBrush strip = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                    {
                        g.FillRectangle(strip, 6f, y - 1f, sz.Width + 8f, sz.Height);
                    }
                    g.DrawString(lines[i], f, shadow, 10f + 1f, y + 1f);
                    g.DrawString(lines[i], f, b, 10f, y);
                    y += sz.Height + 1f;
                }
            }
        }

        private static string Toggle(bool b) { return b ? "on" : "off"; }

        public static string KeyName(int vk)
        {
            switch (vk)
            {
                case 0x01: return "Mouse 1";
                case 0x02: return "Mouse 2";
                case 0x04: return "Mouse 3";
                case 0x05: return "Mouse 4";
                case 0x06: return "Mouse 5";
                case 0x10: return "Shift";
                case 0x11: return "Ctrl";
                case 0x12: return "Alt";
                case 0x20: return "Space";
                case 0x0D: return "Enter";
                case 0x09: return "Tab";
                case 0x14: return "CapsLock";
            }
            if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
            if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);
            try { return new System.Windows.Forms.KeysConverter().ConvertToString((System.Windows.Forms.Keys)vk); }
            catch { return "VK " + vk; }
        }

        private static string TeamName(int team)
        {
            if (team == 1) return "GR";
            if (team == 2) return "BL";
            return "?";
        }
    }
}
