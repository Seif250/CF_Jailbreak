using System;
using System.Collections.Generic;

namespace CFESP
{
    /// <summary>Synthetic snapshot used by --demo to exercise rendering without the game.</summary>
    public static class Demo
    {
        private sealed class Bot
        {
            public string Name;
            public int Team;
            public float X, Y, Z;
            public float Phase;
            public float HealthPhase;
        }

        private static readonly Bot[] Bots =
        {
            new Bot { Name = "Alpha",  Team = 2, X = -160f, Y = 0f, Z =   60f, Phase = 0.2f, HealthPhase = 0.0f },
            new Bot { Name = "Bravo",  Team = 2, X =  140f, Y = 0f, Z =  280f, Phase = 1.7f, HealthPhase = 1.1f },
            new Bot { Name = "Carlos", Team = 1, X = -260f, Y = 0f, Z =  200f, Phase = 2.9f, HealthPhase = 2.0f },
            new Bot { Name = "Dmitri", Team = 2, X =   40f, Y = 0f, Z =  700f, Phase = 3.6f, HealthPhase = 0.7f },
            new Bot { Name = "Echo",   Team = 1, X =  230f, Y = 0f, Z =  520f, Phase = 4.4f, HealthPhase = 1.6f },
            new Bot { Name = "Falcon", Team = 2, X = -340f, Y = 0f, Z = 1050f, Phase = 5.3f, HealthPhase = 2.6f },
            new Bot { Name = "Ghost",  Team = 2, X =  520f, Y = 0f, Z =  -80f, Phase = 0.9f, HealthPhase = 0.3f },
        };

        public static Snapshot Build(int w, int h, double t)
        {
            Snapshot s = new Snapshot();
            s.Time = Environment.TickCount;
            s.Attached = true;
            s.InGame = true;
            s.DrawPrimValid = true;
            s.LocalValid = true;
            s.LocalTeam = 1;
            s.LocalId = 1;
            s.LocalAlive = true;
            s.HasEye = true;
            s.Eye = new Vec3(0f, 170f, -620f);

            Vec3 eye = new Vec3(0f, 170f, -620f);
            Vec3 look = new Vec3(0f, 115f, 0f);
            s.LocalAbs = eye;
            s.View = W2S.LookAtRh(eye, look, new Vec3(0f, 1f, 0f));
            float fovY = 65f * (float)Math.PI / 180f;
            s.Proj = W2S.PerspectiveFovLh(fovY, (float)w / Math.Max(1, h), 1f, 20000f);
            Viewport vp = new Viewport();
            vp.X = 0; vp.Y = 0; vp.Width = w; vp.Height = h; vp.MinZ = 0f; vp.MaxZ = 1f;
            s.Vp = vp;

            for (int i = 0; i < Bots.Length; i++)
            {
                Bot b = Bots[i];
                float sway = (float)Math.Sin(t * 0.55 + b.Phase) * 70f;
                Vec3 foot = new Vec3(b.X + sway, b.Y, b.Z + (float)Math.Cos(t * 0.37 + b.Phase) * 40f);
                float speed = Math.Abs((float)Math.Cos(t * 0.55 + b.Phase));
                float stride = (float)Math.Sin(t * 4.0 + b.Phase) * 18f * (0.3f + speed);
                float arm = (float)Math.Sin(t * 4.0 + b.Phase) * 10f * (0.3f + speed);

                PlayerSnap p = new PlayerSnap();
                p.Name = b.Name;
                p.ClientId = i + 2;
                p.Team = b.Team;
                p.IsAlly = b.Team == s.LocalTeam;
                p.IsEnemy = !p.IsAlly;
                p.Health = (int)Math.Round(100f * (0.55f + 0.45f * Math.Sin(t * 0.8 + b.HealthPhase) * 0.5f + 0.225f));
                if (p.Health < 5) p.Health = 5;
                if (p.Health > 100) p.Health = 100;
                p.Foot = foot;
                p.Abs = foot;
                p.Head = new Vec3(foot.X, foot.Y + 180f, foot.Z);
                p.Distance = Vec3.Distance(p.Abs, eye) * 0.0254f;

                Vec3[] bones = new Vec3[Engine.BoneOrder.Length];
                for (int k = 0; k < bones.Length; k++)
                {
                    int id = Engine.BoneOrder[k];
                    float bx = 0f, by = 0f, bz = 0f;
                    switch (id)
                    {
                        case 1: bx = 0f; by = 100f; bz = 0f; break;
                        case 3: bx = 0f; by = 115f; bz = 0f; break;
                        case 4: bx = 0f; by = 132f; bz = 0f; break;
                        case 5: bx = 0f; by = 152f; bz = 0f; break;
                        case 6: bx = 0f; by = 180f; bz = 0f; break;
                        case 7: bx = 22f; by = 130f; bz = 0f; break;
                        case 8: bx = 28f + arm * 0.4f; by = 112f; bz = 2f; break;
                        case 9: bx = 33f + arm * 0.7f; by = 94f; bz = 4f; break;
                        case 10: bx = 36f + arm * 0.8f; by = 86f; bz = 5f; break;
                        case 14: bx = -22f; by = 130f; bz = 0f; break;
                        case 15: bx = -28f - arm * 0.4f; by = 112f; bz = 2f; break;
                        case 16: bx = -33f - arm * 0.7f; by = 94f; bz = 4f; break;
                        case 17: bx = -36f - arm * 0.8f; by = 86f; bz = 5f; break;
                        case 21: bx = 11f; by = 96f; bz = 0f; break;
                        case 22: bx = 12f; by = 52f; bz = stride * 0.15f; break;
                        case 23: bx = 12f; by = 6f; bz = stride * 0.45f; break;
                        case 25: bx = -11f; by = 96f; bz = 0f; break;
                        case 26: bx = -12f; by = 52f; bz = -stride * 0.15f; break;
                        case 27: bx = -12f; by = 6f; bz = -stride * 0.45f; break;
                    }
                    bones[k] = new Vec3(foot.X + bx, foot.Y + by, foot.Z + bz);
                }
                p.Bones = bones;
                p.HasBones = true;
                s.Players.Add(p);
            }
            s.EntityCount = s.Players.Count + 1;
            return s;
        }
    }
}
