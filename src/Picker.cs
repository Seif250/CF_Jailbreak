using System;
using System.Drawing;
using System.Windows.Forms;

namespace CFESP
{
    /// <summary>
    /// Startup feature picker. The tool shows this once before the overlay starts ("Done" begins
    /// reading; there is no in-game menu). Toggles are also reachable with F1..F11 later.
    /// </summary>
    internal static class Picker
    {
        public static bool Show(Config cfg)
        {
            try { Application.EnableVisualStyles(); } catch { }
            bool accepted = false;
            using (Form f = new Form())
            {
                f.Text = "AppHost";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false;
                f.MinimizeBox = false;
                f.ShowInTaskbar = true;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.TopMost = true;

                int y = 12;
                Label title = new Label();
                title.Text = "Select features";
                title.Font = new Font(f.Font, FontStyle.Bold);
                title.SetBounds(16, y, 280, 20);
                f.Controls.Add(title);
                y += 28;

                CheckBox cbMaster = AddCheck(f, "Master switch", cfg.Master, ref y);
                CheckBox cbBoxes = AddCheck(f, "Boxes", cfg.Boxes, ref y);
                CheckBox cbNames = AddCheck(f, "Names", cfg.Names, ref y);
                CheckBox cbHealth = AddCheck(f, "Health bars", cfg.Health, ref y);
                CheckBox cbDistance = AddCheck(f, "Distance", cfg.Distance, ref y);
                CheckBox cbTraces = AddCheck(f, "Tracelines", cfg.Tracelines, ref y);
                CheckBox cbHead = AddCheck(f, "Head marker", cfg.HeadMarker, ref y);
                CheckBox cbSkeleton = AddCheck(f, "Skeleton", cfg.Skeleton, ref y);
                CheckBox cbTeam = AddCheck(f, "Hide teammates", cfg.TeamFilter, ref y);
                CheckBox cbRadar = AddCheck(f, "Radar", cfg.Radar, ref y);
                CheckBox cbStatus = AddCheck(f, "Show status text", cfg.ShowStatus, ref y);

                y += 8;
                Label lblStyle = new Label();
                lblStyle.Text = "Box style";
                lblStyle.SetBounds(16, y + 4, 100, 20);
                f.Controls.Add(lblStyle);
                ComboBox combo = new ComboBox();
                combo.DropDownStyle = ComboBoxStyle.DropDownList;
                combo.Items.AddRange(new object[] { "Full box", "Corner box", "Filled box" });
                combo.SelectedIndex = Math.Max(0, Math.Min(2, cfg.BoxStyle));
                combo.SetBounds(120, y, 180, 24);
                f.Controls.Add(combo);
                y += 36;

                Label hint = new Label();
                hint.Text = "In game: F1-F11 toggle features, F12 saves, hold END to quit.";
                hint.ForeColor = SystemColors.GrayText;
                hint.SetBounds(16, y, 286, 32);
                f.Controls.Add(hint);
                y += 38;

                Button done = new Button();
                done.Text = "Done";
                done.DialogResult = DialogResult.OK;
                done.SetBounds(120, y, 84, 28);
                f.Controls.Add(done);
                Button quit = new Button();
                quit.Text = "Exit";
                quit.DialogResult = DialogResult.Cancel;
                quit.SetBounds(214, y, 84, 28);
                f.Controls.Add(quit);

                f.AcceptButton = done;
                f.CancelButton = quit;
                f.ClientSize = new Size(320, y + 44);

                if (f.ShowDialog() == DialogResult.OK)
                {
                    cfg.Master = cbMaster.Checked;
                    cfg.Boxes = cbBoxes.Checked;
                    cfg.Names = cbNames.Checked;
                    cfg.Health = cbHealth.Checked;
                    cfg.Distance = cbDistance.Checked;
                    cfg.Tracelines = cbTraces.Checked;
                    cfg.HeadMarker = cbHead.Checked;
                    cfg.Skeleton = cbSkeleton.Checked;
                    cfg.TeamFilter = cbTeam.Checked;
                    cfg.Radar = cbRadar.Checked;
                    cfg.ShowStatus = cbStatus.Checked;
                    cfg.BoxStyle = combo.SelectedIndex < 0 ? 1 : combo.SelectedIndex;
                    cfg.Save();
                    accepted = true;
                }
            }
            return accepted;
        }

        private static CheckBox AddCheck(Form f, string text, bool value, ref int y)
        {
            CheckBox cb = new CheckBox();
            cb.Text = text;
            cb.Checked = value;
            cb.SetBounds(16, y, 280, 22);
            f.Controls.Add(cb);
            y += 24;
            return cb;
        }
    }
}
