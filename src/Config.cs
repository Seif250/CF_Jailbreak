using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CFESP
{
    /// <summary>Layout constants for the generic x64 CrossFire client (see README for provenance).</summary>
    public sealed class Offsets
    {
        // Global pointer RVAs. 0 = resolve by scanning the live module for the registration string.
        public ulong ShellGlobalRva = 0;
        public ulong DrawprimGlobalRva = 0;

        // LTClientShell
        public int EntitySlots = 0x010;
        public int ClntBase = 0x460;
        public int LocalId = 0x4DC;
        public int InGame = 0x4F4;
        public int ShellHealth = 0x2DC;
        public int MaxPlayers = 24;

        // pPlayer
        public int PlayerObject = 0x008;
        public int PlayerClientId = 0x010;
        public int PlayerTeam = 0x011;
        public int PlayerName = 0x012;
        public int PlayerNameLen = 14;
        public int PlayerCharFx = 0x020;
        public int PlayerHealth = 0x04C;
        public int PlayerSize = 0x058;

        // obj
        public int ObjFoot = 0x008;
        public int ObjHead = 0x014;
        public int ObjAbs = 0x1BC;
        public int ObjBones = 0x2978;
        public int BoneStride = 0x40;
        public int BoneHead = 6;

        // CPlayerInfo3rd* slot objects (shell + EntitySlots, one pointer per player). The class differs
        // per player, so every field is read through the class vtable at these indices and the real
        // byte offset is decoded at runtime from the small getter thunk (mov/lea [rcx+disp]).
        public int VtName = 28;          // lea rax,[rcx+disp]  -> inline null-terminated name
        public int VtHealth = 41;        // mov eax,[rcx+disp]  -> int hp
        public int VtCharFx = 44;        // mov rax,[rcx+disp]  -> CharacFX*
        public int VtTeam = 92;          // movzx eax,byte [rcx+disp] -> team (raw 0/1)
        public int VtArmor = 21;         // mov eax,[rcx+disp]  -> int armor
        public int ObjReadSize = 0x2800; // covers every field up to +0x2577 (3 pages)
        // Kernel page-read rate control: every page read maps a one-shot slot through the driver,
        // so the snapshot builder spreads metadata refreshes and caps total pages per tick.
        public int MetaRefreshMs = 1000;      // active slot hp/team/armor/charfx refresh interval
        public int InactiveRefreshMs = 4000;  // hp==0 slots refresh interval
        public int MaxPagesPerTick = 64;      // hard kernel page-read budget per snapshot

        // CharacFX
        public int CharFxPos = 0x1E0;    // Vec3 world position (feet/root)
        public float HeadHeight = 72f;   // head top = foot + (0, HeadHeight, 0)
        public float EyeHeight = 64f;    // camera eye above feet (used when local foot is unavailable)
        public float LocalMaxHoriz = 180f;   // camera-to-local-foot horizontal search radius
        public float LocalMinAbove = -40f;   // eye.y - foot.y lower bound
        public float LocalMaxAbove = 300f;   // eye.y - foot.y upper bound

        // pCharacterFx
        public int CharFxDead = 0x760;   // 0 disables the flag check (health-based death only)
        public bool UseDeadFlag = true;

        // ILTDrawPrim
        public int DpView = 0x2C70;
        public int DpProj = 0x2CB0;
        public int DpViewport = 0x2CF0;

        // CPlayerClntBase
        public int ClntYaw = 0x1EA4;
    }

    public sealed class Config
    {
        public string Path = "CFESP.ini";

        // [general]
        public int DataHz = 20;
        public int RenderFps = 60;
        public bool ShowStatus = false;   // keep off in real games: the panel prints diagnostics/hotkeys

        // [esp]  (ESP is strictly enemies-only; dead players and teammates are never drawn)
        public bool Master = true;
        public bool Boxes = true;
        public int BoxStyle = 1;          // 0 = full box, 1 = corner box, 2 = filled box
        public float BoxThickness = 1.5f;
        public bool Names = true;
        public bool Health = true;
        public bool Distance = true;
        public bool Tracelines = false;
        public bool HeadMarker = false;
        public bool Skeleton = true;
        public float MaxDistance = 0f;    // metres, 0 = unlimited

        // [radar]
        public bool Radar = false;
        public float RadarRange = 50f;
        public int RadarSize = 150;

        // [aimbot]
        public bool AimEnabled = true;
        public int AimKey = 0x05;         // virtual-key code: 1=LMB, 2=RMB, 4=MMB, 5/6=Mouse4/5, or any VK
        public int AimSmooth = 3;         // 1 = fastest .. 20 = slowest
        public int AimTarget = 0;         // 0 = head, 1 = chest
        public bool DrawFov = true;
        public int FovSize = 75;          // radius in client pixels around screen centre
        public int RecoilMode = 0;        // 0 = off, 1 = light (gentle downward nudge while firing)
        public int AimLeadMs = 70;        // max snapshot age (ms) used to lead moving targets
        public float AimLeadScale = 1f;   // 0 = no lead, 1 = full velocity lead (0..2.5)
        public int AimReloadKey = 0x52;   // VK code of reload key (R); 0 = disable reload pause
        public int AimReloadPauseMs = 1800; // pause downward recoil pull after reload key press

        // [colors] 0xRRGGBB
        public int EnemyColor = 0xFF4040;
        public int AllyColor = 0x50DC78;
        public int NameColor = 0xFFFFFF;
        public int LineColor = 0xFFFFFF;
        public int HeadColor = 0xFFFFFF;
        public int FovColor = 0xF0B43C;

        public Offsets Off = new Offsets();

        public static Config Load(string path)
        {
            Config c = new Config();
            c.Path = path;
            bool exists = File.Exists(path);
            if (exists)
            {
                try { c.Parse(File.ReadAllLines(path)); }
                catch { }
            }
            else
            {
                try { c.Save(); } catch { }
            }
            return c;
        }

        private void Parse(string[] lines)
        {
            string section = "";
            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li].Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                // Strip trailing comments first so section headers like "[colors]  # RRGGBB" still parse.
                int comment = line.IndexOf('#');
                if (comment >= 0) line = line.Substring(0, comment).Trim();
                if (line.Length == 0) continue;
                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                int hash = val.IndexOf('#');
                if (hash >= 0) val = val.Substring(0, hash).Trim();
                if (val.Length == 0) continue;

                if (section == "general")
                {
                    if (key == "data_hz") DataHz = ParseInt(val, DataHz);
                    else if (key == "render_fps") RenderFps = ParseInt(val, RenderFps);
                    else if (key == "show_status") ShowStatus = ParseBool(val, ShowStatus);
                }
                else if (section == "esp")
                {
                    if (key == "master") Master = ParseBool(val, Master);
                    else if (key == "boxes") Boxes = ParseBool(val, Boxes);
                    else if (key == "box_style") BoxStyle = ParseInt(val, BoxStyle);
                    else if (key == "box_thickness") BoxThickness = ParseFloat(val, BoxThickness);
                    else if (key == "names") Names = ParseBool(val, Names);
                    else if (key == "health") Health = ParseBool(val, Health);
                    else if (key == "distance") Distance = ParseBool(val, Distance);
                    else if (key == "tracelines") Tracelines = ParseBool(val, Tracelines);
                    else if (key == "head_marker") HeadMarker = ParseBool(val, HeadMarker);
                    else if (key == "skeleton") Skeleton = ParseBool(val, Skeleton);
                    else if (key == "max_distance") MaxDistance = ParseFloat(val, MaxDistance);
                }
                else if (section == "radar")
                {
                    if (key == "radar") Radar = ParseBool(val, Radar);
                    else if (key == "radar_range") RadarRange = ParseFloat(val, RadarRange);
                    else if (key == "radar_size") RadarSize = ParseInt(val, RadarSize);
                }
                else if (section == "aimbot")
                {
                    if (key == "aim_enabled") AimEnabled = ParseBool(val, AimEnabled);
                    else if (key == "aim_key") AimKey = ParseKey(val, AimKey);
                    else if (key == "aim_smooth") AimSmooth = ParseInt(val, AimSmooth);
                    else if (key == "aim_target") AimTarget = ParseTarget(val, AimTarget);
                    else if (key == "draw_fov") DrawFov = ParseBool(val, DrawFov);
                    else if (key == "fov_size") FovSize = ParseInt(val, FovSize);
                    else if (key == "recoil_mode") RecoilMode = ParseRecoilMode(val, RecoilMode);
                    else if (key == "recoil_control") RecoilMode = ParseBool(val, RecoilMode != 0) ? 1 : 0;
                    else if (key == "aim_lead_ms") AimLeadMs = ParseInt(val, AimLeadMs);
                    else if (key == "aim_lead_scale") AimLeadScale = ParseFloat(val, AimLeadScale);
                    else if (key == "reload_key") AimReloadKey = ParseReloadKey(val, AimReloadKey);
                    else if (key == "reload_pause_ms") AimReloadPauseMs = ParseInt(val, AimReloadPauseMs);
                }
                else if (section == "colors")
                {
                    if (key == "enemy") EnemyColor = ParseColor(val, EnemyColor);
                    else if (key == "ally") AllyColor = ParseColor(val, AllyColor);
                    else if (key == "name") NameColor = ParseColor(val, NameColor);
                    else if (key == "line") LineColor = ParseColor(val, LineColor);
                    else if (key == "head") HeadColor = ParseColor(val, HeadColor);
                    else if (key == "fov") FovColor = ParseColor(val, FovColor);
                }
                else if (section == "offsets")
                {
                    if (key == "shell_global_rva") Off.ShellGlobalRva = ParseULong(val, Off.ShellGlobalRva);
                    else if (key == "drawprim_global_rva") Off.DrawprimGlobalRva = ParseULong(val, Off.DrawprimGlobalRva);
                    else if (key == "entity_slots") Off.EntitySlots = ParseHexInt(val, Off.EntitySlots);
                    else if (key == "clnt_base") Off.ClntBase = ParseHexInt(val, Off.ClntBase);
                    else if (key == "local_id") Off.LocalId = ParseHexInt(val, Off.LocalId);
                    else if (key == "in_game") Off.InGame = ParseHexInt(val, Off.InGame);
                    else if (key == "shell_health") Off.ShellHealth = ParseHexInt(val, Off.ShellHealth);
                    else if (key == "max_players") Off.MaxPlayers = ParseInt(val, Off.MaxPlayers);
                    else if (key == "player_object") Off.PlayerObject = ParseHexInt(val, Off.PlayerObject);
                    else if (key == "player_clientid") Off.PlayerClientId = ParseHexInt(val, Off.PlayerClientId);
                    else if (key == "player_team") Off.PlayerTeam = ParseHexInt(val, Off.PlayerTeam);
                    else if (key == "player_name") Off.PlayerName = ParseHexInt(val, Off.PlayerName);
                    else if (key == "player_charfx") Off.PlayerCharFx = ParseHexInt(val, Off.PlayerCharFx);
                    else if (key == "player_health") Off.PlayerHealth = ParseHexInt(val, Off.PlayerHealth);
                    else if (key == "obj_foot") Off.ObjFoot = ParseHexInt(val, Off.ObjFoot);
                    else if (key == "obj_head") Off.ObjHead = ParseHexInt(val, Off.ObjHead);
                    else if (key == "obj_abs") Off.ObjAbs = ParseHexInt(val, Off.ObjAbs);
                    else if (key == "obj_bones") Off.ObjBones = ParseHexInt(val, Off.ObjBones);
                    else if (key == "bone_stride") Off.BoneStride = ParseHexInt(val, Off.BoneStride);
                    else if (key == "charfx_dead") Off.CharFxDead = ParseHexInt(val, Off.CharFxDead);
                    else if (key == "use_dead_flag") Off.UseDeadFlag = ParseBool(val, Off.UseDeadFlag);
                    else if (key == "vt_name") Off.VtName = ParseInt(val, Off.VtName);
                    else if (key == "vt_health") Off.VtHealth = ParseInt(val, Off.VtHealth);
                    else if (key == "vt_charfx") Off.VtCharFx = ParseInt(val, Off.VtCharFx);
                    else if (key == "vt_team") Off.VtTeam = ParseInt(val, Off.VtTeam);
                    else if (key == "vt_armor") Off.VtArmor = ParseInt(val, Off.VtArmor);
                    else if (key == "obj_read_size") Off.ObjReadSize = ParseHexInt(val, Off.ObjReadSize);
                    else if (key == "meta_refresh_ms") Off.MetaRefreshMs = ParseInt(val, Off.MetaRefreshMs);
                    else if (key == "inactive_refresh_ms") Off.InactiveRefreshMs = ParseInt(val, Off.InactiveRefreshMs);
                    else if (key == "max_pages_per_tick") Off.MaxPagesPerTick = ParseInt(val, Off.MaxPagesPerTick);
                    else if (key == "charfx_pos") Off.CharFxPos = ParseHexInt(val, Off.CharFxPos);
                    else if (key == "head_height") Off.HeadHeight = ParseFloat(val, Off.HeadHeight);
                    else if (key == "eye_height") Off.EyeHeight = ParseFloat(val, Off.EyeHeight);
                    else if (key == "local_max_horiz") Off.LocalMaxHoriz = ParseFloat(val, Off.LocalMaxHoriz);
                    else if (key == "local_min_above") Off.LocalMinAbove = ParseFloat(val, Off.LocalMinAbove);
                    else if (key == "local_max_above") Off.LocalMaxAbove = ParseFloat(val, Off.LocalMaxAbove);
                    else if (key == "dp_view") Off.DpView = ParseHexInt(val, Off.DpView);
                    else if (key == "dp_proj") Off.DpProj = ParseHexInt(val, Off.DpProj);
                    else if (key == "dp_viewport") Off.DpViewport = ParseHexInt(val, Off.DpViewport);
                    else if (key == "clnt_yaw") Off.ClntYaw = ParseHexInt(val, Off.ClntYaw);
                }
            }
            if (DataHz < 10) DataHz = 10;
            if (DataHz > 1000) DataHz = 1000;
            if (RenderFps < 5) RenderFps = 5;
            if (RenderFps > 240) RenderFps = 240;
            if (BoxStyle < 0 || BoxStyle > 2) BoxStyle = 1;
            if (BoxThickness < 0.5f) BoxThickness = 0.5f;
            if (BoxThickness > 8f) BoxThickness = 8f;
            if (Off.MaxPlayers < 1 || Off.MaxPlayers > 64) Off.MaxPlayers = 24;
            if (Off.ObjReadSize < 0x2400) Off.ObjReadSize = 0x2400;
            if (Off.ObjReadSize > 0x8000) Off.ObjReadSize = 0x8000;
            if (Off.MetaRefreshMs < 200) Off.MetaRefreshMs = 200;
            if (Off.MetaRefreshMs > 60000) Off.MetaRefreshMs = 60000;
            if (Off.InactiveRefreshMs < Off.MetaRefreshMs) Off.InactiveRefreshMs = Off.MetaRefreshMs;
            if (Off.InactiveRefreshMs > 120000) Off.InactiveRefreshMs = 120000;
            if (Off.MaxPagesPerTick < 16) Off.MaxPagesPerTick = 16;
            if (Off.MaxPagesPerTick > 512) Off.MaxPagesPerTick = 512;
            if (Off.HeadHeight < 20f) Off.HeadHeight = 20f;
            if (Off.HeadHeight > 200f) Off.HeadHeight = 200f;
            if (Off.EyeHeight < 20f) Off.EyeHeight = 20f;
            if (Off.EyeHeight > 200f) Off.EyeHeight = 200f;
            if (RadarSize < 60) RadarSize = 60;
            if (RadarSize > 600) RadarSize = 600;
            if (RadarRange < 5f) RadarRange = 5f;
            if (AimKey < 1 || AimKey > 254) AimKey = 0x02;
            if (AimSmooth < 1) AimSmooth = 1;
            if (AimSmooth > 20) AimSmooth = 20;
            if (AimTarget < 0 || AimTarget > 1) AimTarget = 0;
            if (FovSize < 20) FovSize = 20;
            if (FovSize > 2000) FovSize = 2000;
            if (RecoilMode < 0 || RecoilMode > 1) RecoilMode = 0;
            if (AimLeadMs < 0) AimLeadMs = 0;
            if (AimLeadMs > 200) AimLeadMs = 200;
            if (AimLeadScale < 0f) AimLeadScale = 0f;
            if (AimLeadScale > 2.5f) AimLeadScale = 2.5f;
            if (AimReloadKey < 0 || AimReloadKey > 254) AimReloadKey = 0x52;
            if (AimReloadPauseMs < 0) AimReloadPauseMs = 0;
            if (AimReloadPauseMs > 5000) AimReloadPauseMs = 5000;
        }

        public void Save()
        {
            StringBuilder sb = new StringBuilder();
            CultureInfo inv = CultureInfo.InvariantCulture;
            sb.AppendLine("# AppHost configuration. Generated on first run; edit while the overlay is closed");
            sb.AppendLine("# or change ESP toggles in-game with the function keys and press F12 to save.");
            sb.AppendLine();
            sb.AppendLine("[general]");
            sb.AppendLine("data_hz=" + DataHz.ToString(inv));
            sb.AppendLine("render_fps=" + RenderFps.ToString(inv));
            sb.AppendLine("show_status=" + B(ShowStatus));
            sb.AppendLine();
            sb.AppendLine("[esp]            # enemies only: teammates and dead players are never drawn");
            sb.AppendLine("master=" + B(Master));
            sb.AppendLine("boxes=" + B(Boxes));
            sb.AppendLine("box_style=" + BoxStyle.ToString(inv) + "        # 0=full 1=corner 2=filled");
            sb.AppendLine("box_thickness=" + BoxThickness.ToString("0.##", inv));
            sb.AppendLine("names=" + B(Names));
            sb.AppendLine("health=" + B(Health) + "        # health bar");
            sb.AppendLine("distance=" + B(Distance));
            sb.AppendLine("tracelines=" + B(Tracelines));
            sb.AppendLine("head_marker=" + B(HeadMarker));
            sb.AppendLine("skeleton=" + B(Skeleton));
            sb.AppendLine("max_distance=" + MaxDistance.ToString("0.##", inv) + "   # metres, 0 = unlimited");
            sb.AppendLine();
            sb.AppendLine("[radar]");
            sb.AppendLine("radar=" + B(Radar));
            sb.AppendLine("radar_range=" + RadarRange.ToString("0.##", inv));
            sb.AppendLine("radar_size=" + RadarSize.ToString(inv));
            sb.AppendLine();
            sb.AppendLine("[aimbot]");
            sb.AppendLine("aim_enabled=" + B(AimEnabled) + "      # hold aim_key to pull the mouse toward the target");
            sb.AppendLine("aim_key=" + AimKey.ToString(inv) + "           # 1=LMB 2=RMB 4=MMB 5/6=Mouse4/5, or any virtual-key code");
            sb.AppendLine("aim_smooth=" + AimSmooth.ToString(inv) + "        # 1 = fastest .. 20 = slowest");
            sb.AppendLine("aim_target=" + AimTarget.ToString(inv) + "        # 0=head 1=chest");
            sb.AppendLine("draw_fov=" + B(DrawFov));
            sb.AppendLine("fov_size=" + FovSize.ToString(inv) + "          # circle radius in client pixels");
            sb.AppendLine("recoil_mode=" + RecoilMode.ToString(inv) + "       # 0=off 1=light (gentle mouse nudge while firing)");
            sb.AppendLine("aim_lead_ms=" + AimLeadMs.ToString(inv) + "         # max snapshot age (ms) used to lead moving targets");
            sb.AppendLine("aim_lead_scale=" + AimLeadScale.ToString("0.##", inv) + "     # 0=no lead 1=full velocity lead (up to 2.5)");
            sb.AppendLine("reload_key=" + AimReloadKey.ToString(inv) + "         # virtual-key code of reload (R=82); 0=off");
            sb.AppendLine("reload_pause_ms=" + AimReloadPauseMs.ToString(inv) + "    # pause downward recoil pull this long after reload");
            sb.AppendLine();
            sb.AppendLine("[colors]               # RRGGBB");
            sb.AppendLine("enemy=" + EnemyColor.ToString("X6"));
            sb.AppendLine("ally=" + AllyColor.ToString("X6"));
            sb.AppendLine("name=" + NameColor.ToString("X6"));
            sb.AppendLine("line=" + LineColor.ToString("X6"));
            sb.AppendLine("head=" + HeadColor.ToString("X6"));
            sb.AppendLine("fov=" + FovColor.ToString("X6"));
            sb.AppendLine();
            sb.AppendLine("[offsets]              # generic x64 CrossFire layout; change only for a new game build");
            sb.AppendLine("shell_global_rva=0x" + Off.ShellGlobalRva.ToString("X") + "      # 0 = auto (scan CShell_x64.dll for IClientShell.Default)");
            sb.AppendLine("drawprim_global_rva=0x" + Off.DrawprimGlobalRva.ToString("X") + "   # 0 = auto (scan for ILTDrawPrim.Default)");
            sb.AppendLine("entity_slots=0x" + Off.EntitySlots.ToString("X"));
            sb.AppendLine("clnt_base=0x" + Off.ClntBase.ToString("X"));
            sb.AppendLine("local_id=0x" + Off.LocalId.ToString("X"));
            sb.AppendLine("in_game=0x" + Off.InGame.ToString("X"));
            sb.AppendLine("shell_health=0x" + Off.ShellHealth.ToString("X"));
            sb.AppendLine("max_players=" + Off.MaxPlayers.ToString(inv));
            sb.AppendLine("player_object=0x" + Off.PlayerObject.ToString("X"));
            sb.AppendLine("player_clientid=0x" + Off.PlayerClientId.ToString("X"));
            sb.AppendLine("player_team=0x" + Off.PlayerTeam.ToString("X"));
            sb.AppendLine("player_name=0x" + Off.PlayerName.ToString("X"));
            sb.AppendLine("player_charfx=0x" + Off.PlayerCharFx.ToString("X"));
            sb.AppendLine("player_health=0x" + Off.PlayerHealth.ToString("X"));
            sb.AppendLine("obj_foot=0x" + Off.ObjFoot.ToString("X"));
            sb.AppendLine("obj_head=0x" + Off.ObjHead.ToString("X"));
            sb.AppendLine("obj_abs=0x" + Off.ObjAbs.ToString("X"));
            sb.AppendLine("obj_bones=0x" + Off.ObjBones.ToString("X"));
            sb.AppendLine("bone_stride=0x" + Off.BoneStride.ToString("X"));
            sb.AppendLine("charfx_dead=0x" + Off.CharFxDead.ToString("X") + "     # 0 disables the flag (health-based death only)");
            sb.AppendLine("use_dead_flag=" + B(Off.UseDeadFlag));
            sb.AppendLine("vt_name=" + Off.VtName.ToString(inv));
            sb.AppendLine("vt_health=" + Off.VtHealth.ToString(inv));
            sb.AppendLine("vt_charfx=" + Off.VtCharFx.ToString(inv));
            sb.AppendLine("vt_team=" + Off.VtTeam.ToString(inv));
            sb.AppendLine("vt_armor=" + Off.VtArmor.ToString(inv));
            sb.AppendLine("obj_read_size=0x" + Off.ObjReadSize.ToString("X"));
            sb.AppendLine("meta_refresh_ms=" + Off.MetaRefreshMs.ToString(inv));
            sb.AppendLine("inactive_refresh_ms=" + Off.InactiveRefreshMs.ToString(inv));
            sb.AppendLine("max_pages_per_tick=" + Off.MaxPagesPerTick.ToString(inv));
            sb.AppendLine("charfx_pos=0x" + Off.CharFxPos.ToString("X"));
            sb.AppendLine("head_height=" + Off.HeadHeight.ToString("0.##", inv));
            sb.AppendLine("eye_height=" + Off.EyeHeight.ToString("0.##", inv));
            sb.AppendLine("local_max_horiz=" + Off.LocalMaxHoriz.ToString("0.##", inv));
            sb.AppendLine("local_min_above=" + Off.LocalMinAbove.ToString("0.##", inv));
            sb.AppendLine("local_max_above=" + Off.LocalMaxAbove.ToString("0.##", inv));
            sb.AppendLine("dp_view=0x" + Off.DpView.ToString("X"));
            sb.AppendLine("dp_proj=0x" + Off.DpProj.ToString("X"));
            sb.AppendLine("dp_viewport=0x" + Off.DpViewport.ToString("X"));
            sb.AppendLine("clnt_yaw=0x" + Off.ClntYaw.ToString("X"));
            try { File.WriteAllText(Path, sb.ToString(), new UTF8Encoding(false)); }
            catch { }
        }

        private static string B(bool v) { return v ? "1" : "0"; }

        private static int ParseInt(string s, int def)
        {
            int v;
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            return def;
        }

        private static int ParseHexInt(string s, int def)
        {
            s = s.Trim();
            try
            {
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    return (int)Convert.ToUInt32(s.Substring(2), 16);
                int v;
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            }
            catch { }
            return def;
        }

        private static ulong ParseULong(string s, ulong def)
        {
            s = s.Trim();
            try
            {
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    return Convert.ToUInt64(s.Substring(2), 16);
                ulong v;
                if (ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            }
            catch { }
            return def;
        }

        private static float ParseFloat(string s, float def)
        {
            float v;
            if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            return def;
        }

        private static bool ParseBool(string s, bool def)
        {
            s = s.Trim().ToLowerInvariant();
            if (s == "1" || s == "true" || s == "yes" || s == "on") return true;
            if (s == "0" || s == "false" || s == "no" || s == "off") return false;
            return def;
        }

        private static int ParseColor(string s, int def)
        {
            s = s.Trim();
            string[] parts = s.Split(',');
            try
            {
                if (parts.Length == 3)
                {
                    int r = int.Parse(parts[0].Trim(), CultureInfo.InvariantCulture);
                    int g = int.Parse(parts[1].Trim(), CultureInfo.InvariantCulture);
                    int b = int.Parse(parts[2].Trim(), CultureInfo.InvariantCulture);
                    return (Clamp255(r) << 16) | (Clamp255(g) << 8) | Clamp255(b);
                }
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
                return (int)(Convert.ToUInt32(s, 16) & 0xFFFFFF);
            }
            catch
            {
                return def;
            }
        }

        private static int Clamp255(int v)
        {
            if (v < 0) return 0;
            if (v > 255) return 255;
            return v;
        }

        public static int ParseKey(string s, int def)
        {
            s = s.Trim().ToLowerInvariant();
            if (s == "lmb" || s == "mouse1" || s == "mouse 1" || s == "left") return 0x01;
            if (s == "rmb" || s == "mouse2" || s == "mouse 2" || s == "right") return 0x02;
            if (s == "mmb" || s == "mouse3" || s == "mouse 3" || s == "middle") return 0x04;
            if (s == "mouse4" || s == "mouse 4" || s == "x1" || s == "xbutton1") return 0x05;
            if (s == "mouse5" || s == "mouse 5" || s == "x2" || s == "xbutton2") return 0x06;
            if (s.Length == 1)
            {
                char c = char.ToUpperInvariant(s[0]);
                if (c >= 'A' && c <= 'Z') return (int)c;
            }
            return ParseInt(s, def);
        }

        public static int ParseReloadKey(string s, int def)
        {
            s = s.Trim().ToLowerInvariant();
            if (s == "off" || s == "none" || s == "0" || s == "false") return 0;
            return ParseKey(s, def);
        }

        private static int ParseTarget(string s, int def)
        {
            s = s.Trim().ToLowerInvariant();
            if (s == "head" || s == "0") return 0;
            if (s == "chest" || s == "body" || s == "1") return 1;
            return ParseInt(s, def);
        }

        private static int ParseRecoilMode(string s, int def)
        {
            s = s.Trim().ToLowerInvariant();
            if (s == "off" || s == "none" || s == "0" || s == "false") return 0;
            if (s == "light" || s == "low" || s == "1" || s == "true") return 1;
            return ParseInt(s, def);
        }
    }
}
