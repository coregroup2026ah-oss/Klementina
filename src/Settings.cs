using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32;

namespace Klementina
{
    static class Settings
    {
        // First run: the Windows display language when Klementina has it; otherwise Arabic when an Arabic keyboard is
        // installed (many Arabic speakers run English Windows); otherwise English. Afterwards the user's pick in Settings.
        public static string Lang = DefaultLang();

        static string DefaultLang()
        {
            try
            {
                var ui = System.Globalization.CultureInfo.CurrentUICulture;
                string two = ui.TwoLetterISOLanguageName;
                if (two == "zh")
                    return ui.Name.Contains("Hant") || ui.Name.EndsWith("TW", StringComparison.Ordinal) || ui.Name.EndsWith("HK", StringComparison.Ordinal) || ui.Name.EndsWith("MO", StringComparison.Ordinal) ? "zh-TW" : "zh";
                if (two != "en" && S.IsLanguage(two)) return two;
                foreach (System.Windows.Forms.InputLanguage il in System.Windows.Forms.InputLanguage.InstalledInputLanguages)
                    if (il.Culture.TwoLetterISOLanguageName == "ar") return "ar";
            }
            catch { }
            return "en";
        }
        public static bool DragEnabled = true;
        public static bool HotkeyEnabled = true;
        // shortcuts, as "Ctrl+Alt+Z" (empty: none); the user records any combination in Settings
        public const string DefWheel = "Ctrl+Alt+Z", DefShot = "Alt+Shift+S", DefRecord = "Ctrl+Alt+R", DefText = "Ctrl+Alt+T",
                            DefFull = "Alt+F8", DefStop = "Alt+S";
        public const string OldShot = "Ctrl+Alt+S";     // the screenshot shortcut before 1.5; it still works beside the new one
        public static string HotkeyWheel = DefWheel, HotkeyShot = DefShot, HotkeyRecord = DefRecord, HotkeyText = DefText,
                             HotkeyFull = DefFull, HotkeyStop = DefStop;     // record the whole screen / pause, end the recording
        public static string[] ScreenHotkeys { get { return new[] { HotkeyShot, HotkeyFull, HotkeyStop, HotkeyRecord, HotkeyText }; } }
        /// The key of the wheel shortcut ("Z"), for texts and the second wheel shortcut Alt+Shift+key.
        public static string HotkeyLetter { get { int i = HotkeyWheel.LastIndexOf('+'); return i >= 0 ? HotkeyWheel.Substring(i + 1) : HotkeyWheel; } }
        public static bool ScreenKeys = true, RecordMic = true, CheckUpdates = true;
        public static DateTime LastUpdateCheck = DateTime.MinValue;
        // screen recording
        public static readonly int[] RecordFpsChoices = { 15, 30, 60, 120, 144, 165, 240, 320 };
        public static readonly int[] RecordHeights = { 0, 1440, 1080, 720 };     // 0: the screen's own size, up to 4K
        public static int RecordHeight = 0;
        public static string RecordMicName = "";                                // empty: the Windows default microphone
        public static string ShotDir = "", VideoDir = "";                       // empty: Pictures\Klementina, Videos\Klementina
        public static readonly string[] RecordQualities = { "high", "medium", "small" };
        public static int RecordFps = 30;
        public static string RecordQuality = "medium";
        public static bool RecordCursor = true, RecordHalo = false, RecordClicks = false;
        public static string KeyConvert = "shift", KeyTools = "ctrl", KeyActions = "alt";
        public static int JpegQuality = 85;
        public static string FfmpegPath = "";
        public static bool FirstRun = true;

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Klementina"); } }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static void Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return;
                var d = new Dictionary<string, string>();
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) d[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                }
                string v;
                if (d.TryGetValue("lang", out v)) Lang = S.IsLanguage(v) ? v : "ar";
                if (d.TryGetValue("drag", out v)) DragEnabled = v == "1";
                if (d.TryGetValue("hotkey", out v)) HotkeyEnabled = v == "1";
                if (d.TryGetValue("hotkey_letter", out v) && v.Length == 1 && char.IsLetter(v[0])) HotkeyWheel = "Ctrl+Alt+" + v.ToUpperInvariant();   // before 1.4
                if (d.TryGetValue("hk_wheel", out v) && Hotkey.Valid(v)) HotkeyWheel = v;
                if (d.TryGetValue("hk_shot", out v) && Hotkey.Valid(v)) HotkeyShot = v;
                if (d.TryGetValue("hk_record", out v) && Hotkey.Valid(v)) HotkeyRecord = v;
                if (d.TryGetValue("hk_text", out v) && Hotkey.Valid(v)) HotkeyText = v;
                if (d.TryGetValue("hk_full", out v)) { if (Hotkey.Valid(v)) HotkeyFull = v; } else NewShortcuts();
                if (d.TryGetValue("hk_stop", out v) && Hotkey.Valid(v)) HotkeyStop = v;
                int rh;
                if (d.TryGetValue("rec_height", out v) && int.TryParse(v, out rh) && System.Array.IndexOf(RecordHeights, rh) >= 0) RecordHeight = rh;
                if (d.TryGetValue("rec_mic_name", out v)) RecordMicName = v;
                if (d.TryGetValue("shot_dir", out v)) ShotDir = v;
                if (d.TryGetValue("video_dir", out v)) VideoDir = v;
                if (d.TryGetValue("key_convert", out v)) KeyConvert = v;
                if (d.TryGetValue("key_tools", out v)) KeyTools = v;
                if (d.TryGetValue("key_actions", out v)) KeyActions = v;
                if (d.TryGetValue("jpeg_quality", out v)) { int q; if (int.TryParse(v, out q)) JpegQuality = Math.Max(30, Math.Min(100, q)); }
                if (d.TryGetValue("ffmpeg", out v)) FfmpegPath = v;
                if (d.TryGetValue("first_run", out v)) FirstRun = v == "1";
                if (d.TryGetValue("screen_keys", out v)) ScreenKeys = v == "1";
                if (d.TryGetValue("record_mic", out v)) RecordMic = v == "1";
                if (d.TryGetValue("check_updates", out v)) CheckUpdates = v == "1";
                int fps;
                if (d.TryGetValue("rec_fps", out v) && int.TryParse(v, out fps) && System.Array.IndexOf(RecordFpsChoices, fps) >= 0) RecordFps = fps;
                if (d.TryGetValue("rec_quality", out v) && System.Array.IndexOf(RecordQualities, v) >= 0) RecordQuality = v;
                if (d.TryGetValue("rec_cursor", out v)) RecordCursor = v == "1";
                if (d.TryGetValue("rec_halo", out v)) RecordHalo = v == "1";
                if (d.TryGetValue("rec_clicks", out v)) RecordClicks = v == "1";
                long ticks;
                if (d.TryGetValue("last_update_check", out v) && long.TryParse(v, out ticks)) LastUpdateCheck = new DateTime(ticks, DateTimeKind.Utc);
            }
            catch { }
        }

        /// Settings saved before 1.5: the screenshot moves to its new shortcut unless the user had chosen another, and
        /// a new shortcut that the user already gave to something else stays off.
        internal static void NewShortcuts()
        {
            var mine = new List<string> { HotkeyWheel, "Alt+Shift+" + HotkeyLetter, HotkeyRecord, HotkeyText };
            if (Hotkey.Same(HotkeyShot, OldShot) && !mine.Exists(k => Hotkey.Same(k, DefShot))) HotkeyShot = DefShot;
            mine.Add(HotkeyShot);
            HotkeyFull = mine.Exists(k => Hotkey.Same(k, DefFull)) ? "" : DefFull;
            HotkeyStop = mine.Exists(k => Hotkey.Same(k, DefStop)) ? "" : DefStop;
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, new[] {
                    "lang=" + Lang,
                    "drag=" + (DragEnabled ? "1" : "0"),
                    "hotkey=" + (HotkeyEnabled ? "1" : "0"),
                    "hk_wheel=" + HotkeyWheel,
                    "hk_shot=" + HotkeyShot,
                    "hk_record=" + HotkeyRecord,
                    "hk_text=" + HotkeyText,
                    "hk_full=" + HotkeyFull,
                    "hk_stop=" + HotkeyStop,
                    "rec_height=" + RecordHeight,
                    "rec_mic_name=" + RecordMicName,
                    "shot_dir=" + ShotDir,
                    "video_dir=" + VideoDir,
                    "key_convert=" + KeyConvert,
                    "key_tools=" + KeyTools,
                    "key_actions=" + KeyActions,
                    "jpeg_quality=" + JpegQuality,
                    "ffmpeg=" + FfmpegPath,
                    "first_run=" + (FirstRun ? "1" : "0"),
                    "screen_keys=" + (ScreenKeys ? "1" : "0"),
                    "record_mic=" + (RecordMic ? "1" : "0"),
                    "check_updates=" + (CheckUpdates ? "1" : "0"),
                    "rec_fps=" + RecordFps,
                    "rec_quality=" + RecordQuality,
                    "rec_cursor=" + (RecordCursor ? "1" : "0"),
                    "rec_halo=" + (RecordHalo ? "1" : "0"),
                    "rec_clicks=" + (RecordClicks ? "1" : "0"),
                    "last_update_check=" + LastUpdateCheck.Ticks,
                });
            }
            catch { }
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static bool StartWithWindows
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("Klementina") != null;
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue("Klementina", "\"" + System.Windows.Forms.Application.ExecutablePath + "\"");
                    else k.DeleteValue("Klementina", false);
                }
            }
        }

        public static bool DarkMode
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                        return v is int && (int)v == 0;
                    }
                }
                catch { return false; }
            }
        }

        public static WheelKind? KindForKey(string key)
        {
            if (key == KeyConvert) return WheelKind.Convert;
            if (key == KeyTools) return WheelKind.Tools;
            if (key == KeyActions) return WheelKind.Actions;
            return null;
        }

        public static string KeyFor(WheelKind k)
        {
            return k == WheelKind.Convert ? KeyConvert : k == WheelKind.Tools ? KeyTools : KeyActions;
        }

        public static string KeyLabel(string key)
        {
            return key == "shift" ? "Shift" : key == "ctrl" ? "Ctrl" : "Alt";
        }
    }
}
