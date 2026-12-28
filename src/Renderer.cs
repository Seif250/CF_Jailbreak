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
            if (p.Health <= 0) return; // dead players never get a box/skeleton
            if (p.IsAlly && cfg.TeamFilter) return;
            if (p.IsAlly && !cfg.ShowAllies) return;
            if (cfg.MaxDistance > 0f && p.Distance > 0f && p.Distance > cfg.MaxDistance) return;

            float hx, hy, fx, fy;
            if (!Project(s, p.Head, sc, ox, oy, out hx, out hy)) return;
            if (!Project(s, p.Foot, sc, ox, oy, out fx, out fy)) return;

            float boxH = Math.Abs(fy - hy) * 1.15f;
            if (boxH < 4f || boxH > height * 4f) return;
            float boxW = boxH * 0.6f;
            float x = hx - boxW * 0.5f;
            float y = hy - boxH * 0.15f;
            if (x > width + 200f || x + boxW < -200f || y > height + 200f || y + boxH < -200f) return;

            int rgb = p.IsAlly ? cfg.AllyColor : cfg.EnemyColor;
            Color col = C(rgb, 255);

            float scaleFactor = 1.5f - (p.Distance / 50f);
            if (scaleFactor < 0.6f) scaleFactor = 0.6f;
            if (scaleFactor > 1.2f) scaleFactor = 1.2f;
            float thick = Math.Max(1f, cfg.BoxThickness * scaleFactor);

            if (cfg.Tracelines)
            {
                if (!p.IsAlly || cfg.ShowAllies)
                {
                    float bottomX = width * 0.5f;
                    float bottomY = height - 1f;
                    using (Pen pen = new Pen(C(cfg.LineColor, 190), 1.2f))
                    {
                        g.DrawLine(pen, bottomX, bottomY, x + boxW * 0.5f, y + boxH * 0.5f);
                    }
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
                float bw = 4f;
                float bx = x - bw - 4f;
                float bh = boxH * pct;
                float by = y + boxH - bh;
                using (SolidBrush bg = new SolidBrush(Color.FromArgb(150, 40, 40, 40)))
                {
                    g.FillRectangle(bg, bx, y, bw, boxH);
                }
                using (SolidBrush fg = new SolidBrush(HealthColor(pct)))
                {
                    g.FillRectangle(fg, bx, by, bw, bh);
                }
                using (Pen outline = new Pen(Color.FromArgb(220, 255, 255, 255), 1f))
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
                using (SolidBrush brush = new SolidBrush(C(cfg.HeadColor, 255)))
                {
                    g.FillEllipse(brush, hx - 3f, hy - 3f, 6f, 6f);
                }
            }

            if (cfg.Skeleton)
            {
                using (Pen pen = new Pen(col, 1.4f))
                {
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
                        // New CPlayerInfo3rd/CharacFX layout exposes only the world foot position,
                        // so draw a screen-space stick figure between the projected head and feet.
                        DrawStickSkeleton(g, pen, hx, hy, fx, fy, boxW, boxH);
                    }
                }
            }
        }

        private static void DrawStickSkeleton(Graphics g, Pen pen, float hx, float hy, float fx, float fy, float boxW, float boxH)
        {
            float r = Math.Max(2f, boxH * 0.055f);
            float cx, cy;
            StickPoint(hx, hy, fx, fy, 0.06f, 0f, out cx, out cy);
            g.DrawEllipse(pen, cx - r, cy - r, r * 2f, r * 2f);

            float nx, ny, px, py;
            StickPoint(hx, hy, fx, fy, 0.15f, 0f, out nx, out ny);
            StickPoint(hx, hy, fx, fy, 0.52f, 0f, out px, out py);

            float slx, sly, srx, sry, elx, ely, erx, ery, hlx, hly, hrx, hry;
            StickPoint(hx, hy, fx, fy, 0.20f, -0.22f * boxW, out slx, out sly);
            StickPoint(hx, hy, fx, fy, 0.20f, 0.22f * boxW, out srx, out sry);
            StickPoint(hx, hy, fx, fy, 0.39f, -0.19f * boxW, out elx, out ely);
            StickPoint(hx, hy, fx, fy, 0.39f, 0.19f * boxW, out erx, out ery);
            StickPoint(hx, hy, fx, fy, 0.56f, -0.13f * boxW, out hlx, out hly);
            StickPoint(hx, hy, fx, fy, 0.56f, 0.13f * boxW, out hrx, out hry);

            float hplx, hply, hprx, hpry, klx, kly, krx, kry, flx, fly, frx, fry;
            StickPoint(hx, hy, fx, fy, 0.53f, -0.11f * boxW, out hplx, out hply);
            StickPoint(hx, hy, fx, fy, 0.53f, 0.11f * boxW, out hprx, out hpry);
            StickPoint(hx, hy, fx, fy, 0.76f, -0.10f * boxW, out klx, out kly);
            StickPoint(hx, hy, fx, fy, 0.76f, 0.10f * boxW, out krx, out kry);
            StickPoint(hx, hy, fx, fy, 0.985f, -0.09f * boxW, out flx, out fly);
            StickPoint(hx, hy, fx, fy, 0.985f, 0.09f * boxW, out frx, out fry);

            g.DrawLine(pen, nx, ny, slx, sly);
            g.DrawLine(pen, nx, ny, srx, sry);
            g.DrawLine(pen, slx, sly, elx, ely); g.DrawLine(pen, elx, ely, hlx, hly);
            g.DrawLine(pen, srx, sry, erx, ery); g.DrawLine(pen, erx, ery, hrx, hry);
            g.DrawLine(pen, nx, ny, px, py);
            g.DrawLine(pen, hplx, hply, hprx, hpry);
            g.DrawLine(pen, hplx, hply, klx, kly); g.DrawLine(pen, klx, kly, flx, fly);
            g.DrawLine(pen, hprx, hpry, krx, kry); g.DrawLine(pen, krx, kry, frx, fry);
        }

        // Point along the projected spine (t=0 head top, t=1 feet) with an optional screen-X offset.
        private static void StickPoint(float hx, float hy, float fx, float fy, float t, float dx, out float x, out float y)
        {
            x = hx + (fx - hx) * t + dx;
            y = hy + (fy - hy) * t;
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
                if (p.IsAlly && cfg.TeamFilter) continue;
                if (p.IsAlly && !cfg.ShowAllies) continue;
                float dx = p.Abs.X - s.LocalAbs.X; // +X = east/right
                float dy = p.Abs.Y - s.LocalAbs.Y; // +Y = north/up on the radar
                float metres = (float)Math.Sqrt(dx * dx + dy * dy) / 100f;
                if (metres > range) continue;
                float px = cx + (dx / (range * 100f)) * half;
                float py = cy - (dy / (range * 100f)) * half;
                using (SolidBrush dot = new SolidBrush(C(p.IsAlly ? cfg.AllyColor : cfg.EnemyColor, 255)))
                {
                    g.FillEllipse(dot, px - 2.5f, py - 2.5f, 5f, 5f);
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
            lines.Add("F7 head  F8 bones  F9 team-filter  F10 radar  F11 status  F12 save");
            lines.Add("ESP: " + Toggle(cfg.Master) + "  box " + Toggle(cfg.Boxes) + "  name " + Toggle(cfg.Names) + "  hp " + Toggle(cfg.Health)
                + "  dist " + Toggle(cfg.Distance) + "  line " + Toggle(cfg.Tracelines) + "  head " + Toggle(cfg.HeadMarker)
                + "  bones " + Toggle(cfg.Skeleton) + "  team-filter " + Toggle(cfg.TeamFilter) + "  radar " + Toggle(cfg.Radar));
            lines.Add("AIM: " + Toggle(cfg.AimEnabled) + " key " + KeyName(cfg.AimKey) + " smooth " + cfg.AimSmooth
                + "  fov " + Toggle(cfg.DrawFov) + " " + cfg.FovSize + "px  recoil " + Toggle(cfg.RecoilControl) + " " + cfg.RecoilStrength + "%");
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
