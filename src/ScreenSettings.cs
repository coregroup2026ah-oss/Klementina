using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Klementina
{
    /// Recording and shortcuts: every Klementina shortcut (recorded by pressing it), the microphone, the video size
    /// and where screenshots and recordings are saved. Opened from Settings.
    class ScreenSettingsForm : Form
    {
        public event Action Saved;

        const int Col = 362, Gap = 16, Margin0 = 20, Top0 = 108, CardH = 424;

        static Label Text0(string t, int w, int h = 24)
        {
            return new Label
            {
                Text = t, UseMnemonic = false, AutoSize = false, Size = new Size(w, h), ForeColor = Theme.Ink, BackColor = Theme.Card,
                TextAlign = S.Rtl ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft,
            };
        }

        /// Puts a control in a card at x (counted from the reading side: the right in Arabic).
        static T Place<T>(Control card, T c, int x, int y, int w) where T : Control
        {
            c.Location = new Point(S.Rtl ? Col - x - w : x, y);
            c.Width = w;
            card.Controls.Add(c);
            return c;
        }

        static ComboBox Combo()
        {
            return new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Theme.Ink };
        }

        public ScreenSettingsForm()
        {
            SuspendLayout();
            Text = S.T("scr_title");
            Font = Theme.Body;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(Margin0 * 2 + Col * 2 + Gap, Top0 + CardH + 20 + 66);
            BackColor = Theme.Page;
            Icon = Art.AppIcon(32);
            Ui.ApplyDirection(this);
            var header = Theme.Header(S.T("scr_title"), S.T("scr_sub"));
            int x1 = Margin0, x2 = Margin0 + Col + Gap;

            // ---- shortcuts ----
            var keys = new CardPanel(S.T("scr_shortcuts")) { Location = new Point(x1, Top0), Size = new Size(Col, CardH) };
            var rows = new[]
            {
                new { Label = S.T("hk_wheel"), Value = Settings.HotkeyWheel, Def = Settings.DefWheel },
                new { Label = S.T("screenshot"), Value = Settings.HotkeyShot, Def = Settings.DefShot },
                new { Label = S.T("hk_full"), Value = Settings.HotkeyFull, Def = Settings.DefFull },
                new { Label = S.T("hk_stop"), Value = Settings.HotkeyStop, Def = Settings.DefStop },
                new { Label = S.T("rec_area"), Value = Settings.HotkeyRecord, Def = Settings.DefRecord },
                new { Label = S.T("screen_text"), Value = Settings.HotkeyText, Def = Settings.DefText },
            };
            var boxes = new List<HotkeyBox>();
            var tips = new ToolTip();
            for (int i = 0; i < rows.Length; i++)
            {
                int y = 52 + i * 48;
                Place(keys, Text0(rows[i].Label, 130, 40), 18, y - 4, 130);
                var box = Place(keys, new HotkeyBox { Default = rows[i].Def, Value = rows[i].Value, Height = 30 }, 154, y + 2, 150);
                boxes.Add(box);
                var reset = Place(keys, new Button
                {
                    Text = "↺", Height = 30, FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Theme.Accent,
                    Cursor = Cursors.Hand, Font = new Font("Segoe UI Symbol", 11f), TabStop = false,
                }, 312, y + 2, 32);
                reset.FlatAppearance.BorderColor = Color.FromArgb(240, 200, 170);
                tips.SetToolTip(reset, S.T("hk_default") + ": " + rows[i].Def);
                reset.Click += (s, e) => box.Value = box.Default;
            }
            var hint = Place(keys, Text0(S.T("hk_hint"), Col - 36, 74), 18, 52 + 6 * 48 + 4, Col - 36);
            hint.ForeColor = Theme.Muted;
            hint.TextAlign = S.Rtl ? ContentAlignment.TopRight : ContentAlignment.TopLeft;

            // ---- recording ----
            var rec = new CardPanel(S.T("scr_recording")) { Location = new Point(x2, Top0), Size = new Size(Col, 183) };
            Place(rec, Text0(S.T("scr_mic"), Col - 36, 22), 18, 48, Col - 36).ForeColor = Theme.Muted;
            var mic = Place(rec, Combo(), 18, 72, Col - 36);
            mic.Items.Add(S.T("mic_default"));
            var mics = Microphone.DshowNames();
            // a chosen microphone that isn't plugged in right now stays in the list, so it isn't lost by saving
            if (Settings.RecordMicName.Length > 0 && !mics.Contains(Settings.RecordMicName)) mics.Add(Settings.RecordMicName);
            foreach (var m in mics) mic.Items.Add(m);
            mic.SelectedIndex = Math.Max(0, mics.IndexOf(Settings.RecordMicName) + 1);
            Place(rec, Text0(S.T("rec_res"), Col - 36, 22), 18, 110, Col - 36).ForeColor = Theme.Muted;
            var res = Place(rec, Combo(), 18, 134, Col - 36);
            var screen = Screen.PrimaryScreen.Bounds.Size;
            res.Items.Add(S.T("rec_res_screen") + "  (" + ScreenRecorder.OutputSize(screen, 0).Width + "×" + ScreenRecorder.OutputSize(screen, 0).Height + ")");
            foreach (int h in Settings.RecordHeights.Skip(1)) res.Items.Add(h + "p");
            res.SelectedIndex = Math.Max(0, Array.IndexOf(Settings.RecordHeights, Settings.RecordHeight));

            // ---- folders ----
            var save = new CardPanel(S.T("scr_folders")) { Location = new Point(x2, Top0 + 183 + 14), Size = new Size(Col, CardH - 183 - 14) };
            Func<int, string, string, Environment.SpecialFolder, TextBox> folderRow = (y, label, value, root) =>
            {
                Place(save, Text0(label, Col - 36, 22), 18, y, Col - 36).ForeColor = Theme.Muted;
                string def = ScreenTools.DefaultFolder(root);
                var box = Place(save, new TextBox { Text = value.Length > 0 ? value : def, BorderStyle = BorderStyle.FixedSingle, RightToLeft = RightToLeft.No }, 18, y + 26, Col - 36 - 112);
                var browse = Place(save, Theme.MakeButton(S.T("set_browse"), false), Col - 18 - 104, y + 24, 104);
                browse.Height = 30;
                browse.Click += (s, e) =>
                {
                    using (var d = new FolderBrowserDialog { SelectedPath = Directory.Exists(box.Text) ? box.Text : def, ShowNewFolderButton = true })
                        if (d.ShowDialog(this) == DialogResult.OK) box.Text = d.SelectedPath;
                };
                return box;
            };
            var shots = folderRow(48, S.T("dir_shots"), Settings.ShotDir, Environment.SpecialFolder.MyPictures);
            var videos = folderRow(110, S.T("dir_videos"), Settings.VideoDir, Environment.SpecialFolder.MyVideos);

            // ---- footer ----
            var footer = new Panel { Dock = DockStyle.Bottom, Height = 66, BackColor = Theme.FooterBack };
            var ok = Theme.MakeButton(S.T("set_save"), true);
            var cancel = Theme.MakeButton(S.T("set_cancel"), false);
            ok.Location = new Point(ClientSize.Width - Margin0 - ok.Width * 2 - 10, 14);
            cancel.Location = new Point(ClientSize.Width - Margin0 - cancel.Width, 14);
            cancel.Click += (s, e) => Close();
            ok.Click += (s, e) =>
            {
                var picked = boxes.Select(b => b.Value).Where(v => v.Length > 0).ToList();
                for (int i = 0; i < picked.Count; i++)
                    for (int j = i + 1; j < picked.Count; j++)
                        if (Hotkey.Same(picked[i], picked[j])) { MessageBox.Show(this, S.T("hk_dup") + "\n" + picked[i], Text); return; }
                Settings.HotkeyWheel = boxes[0].Value;
                Settings.HotkeyShot = boxes[1].Value;
                Settings.HotkeyFull = boxes[2].Value;
                Settings.HotkeyStop = boxes[3].Value;
                Settings.HotkeyRecord = boxes[4].Value;
                Settings.HotkeyText = boxes[5].Value;
                Settings.RecordMicName = mic.SelectedIndex > 0 ? (string)mic.SelectedItem : "";
                Settings.RecordHeight = Settings.RecordHeights[Math.Max(0, res.SelectedIndex)];
                Settings.ShotDir = Chosen(shots.Text, Environment.SpecialFolder.MyPictures);
                Settings.VideoDir = Chosen(videos.Text, Environment.SpecialFolder.MyVideos);
                Settings.Save();
                if (Saved != null) Saved();
                Close();
            };
            footer.Controls.Add(ok);
            footer.Controls.Add(cancel);

            Controls.AddRange(new Control[] { keys, rec, save, footer, header });
            AcceptButton = ok; CancelButton = cancel;
            ActiveControl = ok;     // not a shortcut box: it would start listening at once
            float k = SettingsForm.TestScale > 0 ? SettingsForm.TestScale : Native.ScaleAt(Cursor.Position);
            if (k > 1.01f) Scale(new SizeF(k, k));
            ResumeLayout(false);
            PerformLayout();
        }

        /// A folder box's value for the settings: empty when it is the default one (so it follows a moved Pictures).
        static string Chosen(string text, Environment.SpecialFolder root)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) return "";
            try
            {
                if (string.Equals(Path.GetFullPath(text).TrimEnd('\\'), ScreenTools.DefaultFolder(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return "";
                return Path.GetFullPath(text);
            }
            catch { return ""; }
        }
    }
}
