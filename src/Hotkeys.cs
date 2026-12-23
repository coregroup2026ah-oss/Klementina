using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Klementina
{
    /// A keyboard shortcut written as text ("Ctrl+Alt+Z", "Win+Shift+F9"), as kept in the settings.
    static class Hotkey
    {
        public const uint ModAlt = 0x0001, ModCtrl = 0x0002, ModShift = 0x0004, ModWin = 0x0008, NoRepeat = 0x4000;

        /// Modifiers (for RegisterHotKey) and virtual key of a shortcut; false for an empty or unreadable one.
        public static bool Parse(string text, out uint mods, out uint vk)
        {
            mods = 0; vk = 0;
            if (string.IsNullOrEmpty(text)) return false;
            var parts = text.Split('+').Select(p => p.Trim()).ToList();
            // a shortcut on the plus key itself ("Ctrl++") splits into an empty last part
            if (parts.Count >= 2 && parts[parts.Count - 1] == "" && parts[parts.Count - 2] == "") { parts.RemoveAt(parts.Count - 1); parts[parts.Count - 1] = "+"; }
            for (int i = 0; i < parts.Count - 1; i++)
            {
                switch (parts[i].ToLowerInvariant())
                {
                    case "ctrl": mods |= ModCtrl; break;
                    case "alt": mods |= ModAlt; break;
                    case "shift": mods |= ModShift; break;
                    case "win": mods |= ModWin; break;
                    default: return false;
                }
            }
            Keys k;
            if (!KeyOf(parts[parts.Count - 1], out k)) return false;
            vk = (uint)k;
            return true;
        }

        public static bool Valid(string text) { uint m, k; return string.IsNullOrEmpty(text) || Parse(text, out m, out k); }

        static bool KeyOf(string name, out Keys k)
        {
            k = Keys.None;
            if (name == "+") { k = Keys.Oemplus; return true; }
            if (name.Length == 1 && name[0] >= '0' && name[0] <= '9') { k = Keys.D0 + (name[0] - '0'); return true; }
            if (name.Length == 1 && char.IsLetter(name[0])) { k = (Keys)char.ToUpperInvariant(name[0]); return k >= Keys.A && k <= Keys.Z; }
            try { k = (Keys)Enum.Parse(typeof(Keys), name, true); }
            catch { return false; }
            return k != Keys.None && (k & Keys.Modifiers) == 0 && !IsModifier(k);   // "Alt" alone parses as a modifier flag
        }

        public static bool IsModifier(Keys k)
        {
            return k == Keys.ControlKey || k == Keys.LControlKey || k == Keys.RControlKey || k == Keys.Menu || k == Keys.LMenu || k == Keys.RMenu ||
                   k == Keys.ShiftKey || k == Keys.LShiftKey || k == Keys.RShiftKey || k == Keys.LWin || k == Keys.RWin;
        }

        static string KeyName(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((char)('0' + (k - Keys.D0))).ToString();
            if (k >= Keys.A && k <= Keys.Z) return ((char)k).ToString();
            if (k == Keys.Oemplus) return "+";
            if (k == Keys.Snapshot) return "PrintScreen";
            return k.ToString();
        }

        public static string Format(bool ctrl, bool alt, bool shift, bool win, Keys key)
        {
            string s = (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "") + (win ? "Win+" : "");
            return key == Keys.None ? s : s + KeyName(key);
        }

        /// Keys that make a shortcut on their own: the F keys, Print Screen, Pause and the like. Anything else needs
        /// Ctrl, Alt or Win (Shift alone just types a capital letter).
        public static bool Standalone(Keys k)
        {
            return (k >= Keys.F1 && k <= Keys.F24) || k == Keys.Snapshot || k == Keys.Pause || k == Keys.Scroll ||
                   (k >= Keys.BrowserBack && k <= Keys.LaunchApplication2);
        }

        /// The same shortcut, whatever way it was written ("alt+ctrl+z" and "Ctrl+Alt+Z").
        public static bool Same(string a, string b)
        {
            uint m1, k1, m2, k2;
            return Parse(a, out m1, out k1) && Parse(b, out m2, out k2) && m1 == m2 && k1 == k2;
        }
    }

    /// A box that records the shortcut the user presses. While it has the focus, Klementina's own shortcuts are
    /// switched off (or they would fire instead of reaching the box). Backspace or Delete clears it (no shortcut).
    class HotkeyBox : TextBox
    {
        /// true while a box is waiting for keys: the app takes its shortcuts away, and gives them back after.
        public static event Action<bool> Capturing;

        string value = "";
        bool listening;
        public string Default = "";

        public HotkeyBox()
        {
            ShortcutsEnabled = false;
            ReadOnly = false;
            TextAlign = HorizontalAlignment.Center;
            BorderStyle = BorderStyle.FixedSingle;
            RightToLeft = RightToLeft.No;       // "Ctrl+Alt+Z" reads left to right in every language
            BackColor = Color.White;
            Cursor = Cursors.Hand;
        }

        public string Value
        {
            get { return value; }
            set { this.value = value ?? ""; ShowValue(); }
        }

        void ShowValue() { Text = value.Length > 0 ? value : S.T("hk_none"); ForeColor = value.Length > 0 ? Theme.Ink : Theme.Muted; }

        protected override void OnEnter(EventArgs e)
        {
            base.OnEnter(e);
            listening = true;
            if (Capturing != null) Capturing(true);
            Text = S.T("hk_press");
            ForeColor = Theme.Accent;
            BackColor = Color.FromArgb(255, 244, 232);
        }

        protected override void OnLeave(EventArgs e)
        {
            base.OnLeave(e);
            BackColor = Color.White;
            ShowValue();
            StopListening();
        }

        void StopListening()
        {
            if (!listening) return;
            listening = false;
            if (Capturing != null) Capturing(false);
        }

        // closing the window while the box listens (the X button) doesn't always send Leave: give the shortcuts back
        protected override void OnHandleDestroyed(EventArgs e) { StopListening(); base.OnHandleDestroyed(e); }

        protected override bool IsInputKey(Keys keyData) { return true; }   // Tab, arrows and Enter are keys too here

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // Alt+letter and F10 would go to the window's menu handling: take them here
            const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
            if (msg.Msg == WM_KEYDOWN || msg.Msg == WM_SYSKEYDOWN) { Take(keyData & Keys.KeyCode); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e) { e.SuppressKeyPress = true; e.Handled = true; }
        protected override void OnKeyPress(KeyPressEventArgs e) { e.Handled = true; }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            // Print Screen arrives only as a key-up
            if (e.KeyCode == Keys.Snapshot) Take(Keys.Snapshot);
            else if (Hotkey.IsModifier(e.KeyCode) && Focused && Text != S.T("hk_press") && !Mods().Any()) Text = S.T("hk_press");
            e.Handled = true;
        }

        static bool Down(Keys k) { return (Native.GetKeyState((int)k) & 0x8000) != 0; }
        static bool[] Modz() { return new[] { Down(Keys.ControlKey), Down(Keys.Menu), Down(Keys.ShiftKey), Down(Keys.LWin) || Down(Keys.RWin) }; }
        static System.Collections.Generic.IEnumerable<bool> Mods() { return Modz().Where(b => b); }

        void Take(Keys key)
        {
            var m = Modz();
            bool ctrl = m[0], alt = m[1], shift = m[2], win = m[3];
            if (Hotkey.IsModifier(key)) { Text = Hotkey.Format(ctrl, alt, shift, win, Keys.None) + "…"; return; }
            if (!ctrl && !alt && !shift && !win)
            {
                if (key == Keys.Escape) { Parent.SelectNextControl(this, true, true, true, true); return; }   // keep what was there
                if (key == Keys.Back || key == Keys.Delete) { value = ""; Text = S.T("hk_none"); ForeColor = Theme.Muted; return; }
                if (key == Keys.Tab) { Parent.SelectNextControl(this, true, true, true, true); return; }
            }
            if (!ctrl && !alt && !win && !Hotkey.Standalone(key)) { Text = S.T("hk_need_mod"); return; }
            value = Hotkey.Format(ctrl, alt, shift, win, key);
            Text = value;
            ForeColor = Theme.Ink;
            // move on, so the next key press doesn't overwrite it by accident
            Parent.SelectNextControl(this, true, true, true, true);
        }
    }
}
