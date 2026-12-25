using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace Klementina
{
    /// Runs every non-interactive operation on generated sample files and renders wheel snapshots.
    /// Usage: SelfTest.exe <empty work dir>
    static class SelfTest
    {
        [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int rop);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);

        /// The screen as a recorder sees it, including see-through (layered) windows.
        static void GrabWithLayers(Bitmap b, Point at)
        {
            using (var g = Graphics.FromImage(b))
            {
                IntPtr dst = g.GetHdc(), src = GetDC(IntPtr.Zero);
                BitBlt(dst, 0, 0, b.Width, b.Height, src, at.X, at.Y, 0x00CC0020 | 0x40000000);
                ReleaseDC(IntPtr.Zero, src);
                g.ReleaseHdc(dst);
            }
        }

        static StringBuilder log = new StringBuilder();
        static readonly DateTime started = DateTime.Now;
        static int pass, fail, skip;

        /// A picture with a QR code and something else on it: "other" is drawn as bars of the given height.
        static string CodePicture(string dir, string name, int barHeight, RotateFlipType turn)
        {
            string file = Path.Combine(dir, name + ".png");
            bool sideways = turn == RotateFlipType.Rotate90FlipNone || turn == RotateFlipType.Rotate270FlipNone;
            var qr = new ZXing.BarcodeWriter { Format = ZXing.BarcodeFormat.QR_CODE, Options = new ZXing.Common.EncodingOptions { Width = 300, Height = 300, Margin = 2 } };
            var ean = new ZXing.BarcodeWriter { Format = ZXing.BarcodeFormat.EAN_13, Options = new ZXing.Common.EncodingOptions { Width = 520, Height = 200, Margin = 12, PureBarcode = true } };
            using (var bmp = new Bitmap(1200, 800))
            {
                using (var g = Graphics.FromImage(bmp))
                using (var q = qr.Write("https://example.com/a"))
                using (var e = ean.Write("6291041500213"))
                {
                    g.Clear(Color.White);
                    if (!sideways) g.DrawImage(q, new Rectangle(60, 440, 300, 300));   // the library finds no sideways bars next to a QR code
                    g.DrawImage(e, new Rectangle(560, 120, e.Width, barHeight), new Rectangle(0, 20, e.Width, barHeight), GraphicsUnit.Pixel);
                }
                bmp.RotateFlip(turn);
                bmp.Save(file, ImageFormat.Png);
            }
            return file;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr h, out uint affinity);

        /// Next to NVIDIA's recorder a whole-screen recording begins when its notice has gone.
        static void AfterNotice()
        {
            while (Application.OpenForms.Cast<Form>().Any(f => f is RecordNotice)) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
        }

        static void Pump(int ms)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
        }

        /// The average colour of one spot in every picture of a video.
        static List<Color> Spot(string video, Rectangle r, string raw)
        {
            string log;
            Ops.TryDelete(raw);
            Ops.Run(Engines.Ffmpeg, "-hide_banner -loglevel error -y -i " + Ops.Q(video) + " -an -vf crop=" + r.Width + ":" + r.Height + ":" + r.X + ":" + r.Y + ",scale=1:1:flags=area -f rawvideo -pix_fmt rgb24 " + Ops.Q(raw), out log);
            var b = File.ReadAllBytes(raw);
            return Enumerable.Range(0, b.Length / 3).Select(i => Color.FromArgb(b[i * 3], b[i * 3 + 1], b[i * 3 + 2])).ToList();
        }

        static bool Near(Color a, Color b, int d) { return Math.Abs(a.R - b.R) <= d && Math.Abs(a.G - b.G) <= d && Math.Abs(a.B - b.B) <= d; }

        static double Seconds(string ffmpegLog, string what)
        {
            var m = System.Text.RegularExpressions.Regex.Matches(ffmpegLog, what);
            if (m.Count == 0) return 0;
            var g = m[m.Count - 1].Groups;
            return int.Parse(g[1].Value) * 3600 + int.Parse(g[2].Value) * 60 + double.Parse(g[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        static void Press(params byte[] keys)
        {
            foreach (var k in keys) keybd_event(k, 0, 0, UIntPtr.Zero);
            foreach (var k in keys.Reverse()) keybd_event(k, 0, 2, UIntPtr.Zero);
        }

        /// How much of the taskbar looks as it did in an earlier picture, 0 to 1.
        static double Same(Bitmap a, Bitmap b)
        {
            int same = 0, all = 0;
            for (int y = 2; y < a.Height; y += 4) for (int x = 2; x < a.Width; x += 4) { all++; if (Near(a.GetPixel(x, y), b.GetPixel(x, y), 24)) same++; }
            return all == 0 ? 0 : same / (double)all;
        }

        static Bitmap Shot(Rectangle r)
        {
            var b = new Bitmap(r.Width, r.Height);
            using (var g = Graphics.FromImage(b)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
            return b;
        }

        /// A window as large as the screen makes Windows take the taskbar away, as for a film: a whole-screen recording must not.
        static void TaskbarTest(string od, Action<string, bool, string> check)
        {
            var scr = Screen.PrimaryScreen.Bounds;
            var work = Screen.PrimaryScreen.WorkingArea;
            var bar = Rectangle.FromLTRB(scr.Left, work.Bottom, scr.Right, scr.Bottom);
            if (bar.Height < 20) { Console.WriteLine("skip taskbar: not at the bottom of the main screen, or hiding by itself"); return; }
            NvidiaRecorder.Pretend = true;
            string v = Path.Combine(od, "taskbar.mp4"), last = Path.Combine(od, "taskbar-last.png"), log;
            Ops.TryDelete(v);
            using (var before = Shot(bar))
            {
                var rec = new ScreenRecorder(scr, v);
                rec.Start(); AfterNotice(); Pump(2500);
                double during, paused, video = 0;
                using (var b = Shot(bar)) { during = Same(before, b); b.Save(Path.Combine(od, "taskbar-during.png"), ImageFormat.Png); }
                rec.TogglePause(); Pump(1200);
                using (var b = Shot(bar)) paused = Same(before, b);
                rec.Stop();
                Ops.Run(Engines.Ffmpeg, "-hide_banner -loglevel error -y -sseof -0.3 -i " + Ops.Q(v) + " -frames:v 1 " + Ops.Q(last), out log);
                if (File.Exists(last)) using (var f = new Bitmap(last)) if (f.Size == scr.Size) using (var c = f.Clone(new Rectangle(0, bar.Y - scr.Y, bar.Width, bar.Height), PixelFormat.Format32bppArgb)) video = Same(before, c);
                check("the taskbar stays during a whole-screen recording", during > 0.9 && paused > 0.9 && video > 0.9,
                      "same during " + during.ToString("0.00") + "  in the pause " + paused.ToString("0.00") + "  in the video " + video.ToString("0.00"));
            }
            NvidiaRecorder.Pretend = null;
        }

        /// What moves right after a still time must be in the video from its first moment: a square stands still for three
        /// seconds, then brightens evenly for 0.6 s, and the yellow circle crosses the screen beside it.
        static void MotionTest(string od, Action<string, bool, string> check)
        {
            var scr = Screen.PrimaryScreen.Bounds;
            string v = Path.Combine(od, "motion.mp4"); Ops.TryDelete(v);
            bool mic = Settings.RecordMic, halo = Settings.RecordHalo, clicks = Settings.RecordClicks, arrow = Settings.RecordCursor;
            Settings.RecordMic = Settings.RecordCursor = Settings.RecordClicks = false; Settings.RecordHalo = true;
            NvidiaRecorder.Pretend = true;
            const int ms = 600;
            using (var square = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(scr.X + 300, scr.Y + 240, 900, 300), TopMost = true, ShowInTaskbar = false, BackColor = Color.Black })
            {
                square.Show(); Pump(200);
                CursorHalo.TestAt = new Point(scr.X + 400, scr.Y + 450);
                var rec = new ScreenRecorder(scr, v);
                rec.Start(); AfterNotice(); Pump(3000);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < ms)
                {
                    int g = (int)(sw.ElapsedMilliseconds * 255 / ms);
                    using (var gr = square.CreateGraphics()) using (var b = new SolidBrush(Color.FromArgb(g, g, g))) gr.FillRectangle(b, 0, 0, 900, 120);
                    CursorHalo.TestAt = new Point(scr.X + 400 + (int)sw.ElapsedMilliseconds, scr.Y + 450);
                    Application.DoEvents(); System.Threading.Thread.Sleep(1);
                }
                Pump(400); rec.Stop();
                CursorHalo.TestAt = null;
            }
            NvidiaRecorder.Pretend = null;
            Settings.RecordMic = mic; Settings.RecordHalo = halo; Settings.RecordClicks = clicks; Settings.RecordCursor = arrow;
            var levels = Spot(v, new Rectangle(340, 270, 40, 40), Path.Combine(od, "spot.raw")).Select(c => (int)c.G).ToList();
            int leap = 0;
            for (int i = 1; i < levels.Count; i++) leap = Math.Max(leap, levels[i] - levels[i - 1]);
            // the circle's way, as a strip: how many pictures show it at a new place
            string raw = Path.Combine(od, "strip.raw"), log; Ops.TryDelete(raw);
            Ops.Run(Engines.Ffmpeg, "-hide_banner -loglevel error -y -i " + Ops.Q(v) + " -an -vf crop=800:8:340:446,scale=800:1:flags=area -f rawvideo -pix_fmt gray " + Ops.Q(raw), out log);
            var strip = File.ReadAllBytes(raw);
            int places = 0, last = -1, jump = 0;
            for (int f = 0; f + 800 <= strip.Length; f += 800)
            {
                int first = Array.FindIndex(strip, f, 800, q => q > 60); if (first < 0) continue; first -= f;
                if (last >= 0 && Math.Abs(first - last) > 1) { places++; jump = Math.Max(jump, Math.Abs(first - last)); }
                last = first;
            }
            Ops.TryDelete(raw);
            check("movement after a still time is all there", levels.Count > 0 && levels.Max() > 230 && leap < 40, "reached " + (levels.Count > 0 ? levels.Max() : 0) + ", biggest leap " + leap + " of 255 (" + leap * ms / 255 + " ms missing)  " + ScreenRecorder.LastGrabber);
            check("the yellow circle follows smoothly", places > 0 && jump < 60, places + " places in " + ms + " ms, biggest step " + jump + " px");
        }

        /// True when .NET's clean-up of unused objects runs to its end.
        static bool CleanUpRuns()
        {
            GC.Collect(); GC.Collect();
            var th = new System.Threading.Thread(GC.WaitForPendingFinalizers) { IsBackground = true };
            th.SetApartmentState(System.Threading.ApartmentState.MTA);
            th.Start();
            return th.Join(4000);
        }

        /// Windows' HEIF codec can leave that clean-up stuck. Starting must not cause it, and recording must begin all the same.
        static void StuckTest(string od, Action<string, bool, string> check)
        {
            Engines.Refresh(); Pump(2500);
            check("the start leaves nothing stuck", CleanUpRuns(), "heic " + Engines.Heic);
            Program.TestResults.Clear();
            ImageOps.CanWriteHeic();
            bool runs = CleanUpRuns();
            Settings.RecordMic = true;
            NvidiaRecorder.Pretend = true;
            string v = Path.Combine(od, "stuck.mp4"); Ops.TryDelete(v);
            var scr = Screen.PrimaryScreen.Bounds;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var rec = new ScreenRecorder(scr, v);
            rec.Start(); AfterNotice();
            long began = sw.ElapsedMilliseconds;
            Pump(800); rec.Stop();
            NvidiaRecorder.Pretend = null;
            check("recording begins with the clean-up " + (runs ? "running" : "stuck"), File.Exists(v) && began < 8000, "after " + began + " ms");
        }

        static int RecordTests(string od)
        {
            Settings.Load(); Settings.Lang = "ar"; Engines.Refresh(); Native.MakeDpiAware();
            Directory.CreateDirectory(od);
            int ok = 0, bad = 0;
            Action<string, bool, string> check = (name, pass, info) => { if (pass) ok++; else bad++; Console.WriteLine((pass ? "ok   " : "FAIL ") + name + "  " + info); };
            const string time = @"(\d+):(\d+):([\d.]+)";
            var scr = Screen.PrimaryScreen.Bounds;
            Settings.CheckUpdates = false; Settings.FirstRun = false; Settings.ScreenKeys = true; Settings.HotkeyEnabled = false;
            Settings.RecordHeight = 0; Settings.RecordHalo = Settings.RecordClicks = false;

            // 1. settings from before 1.5
            Action<string, string, string, string> old = (w, s, r, t) => { Settings.HotkeyWheel = w; Settings.HotkeyShot = s; Settings.HotkeyRecord = r; Settings.HotkeyText = t; Settings.NewShortcuts(); };
            old("Ctrl+Alt+Z", "Ctrl+Alt+S", "Ctrl+Alt+R", "Ctrl+Alt+T");
            check("old settings: defaults", Settings.HotkeyShot == "Alt+Shift+S" && Settings.HotkeyFull == "Alt+F8" && Settings.HotkeyStop == "Alt+S", string.Join(" ", Settings.ScreenHotkeys));
            old("Ctrl+Alt+Z", "PrintScreen", "Alt+F8", "Ctrl+Alt+T");
            check("old settings: the user's own", Settings.HotkeyShot == "PrintScreen" && Settings.HotkeyFull == "" && Settings.HotkeyStop == "Alt+S", string.Join(" ", Settings.ScreenHotkeys));
            old("Ctrl+Shift+S", "Ctrl+Alt+S", "Alt+S", "Ctrl+Alt+T");
            check("old settings: taken by the wheel", Settings.HotkeyShot == "Ctrl+Alt+S" && Settings.HotkeyFull == "Alt+F8" && Settings.HotkeyStop == "", string.Join(" ", Settings.ScreenHotkeys));
            Settings.HotkeyStop = "Alt+S";
            old("Ctrl+Alt+Z", "Ctrl+Alt+S", "Ctrl+Alt+R", "Ctrl+Alt+T");

            // 2. a pause: red before it, green while it lasts, blue after it. No green and no bar may be in the video.
            var mark = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(scr.X + 300, scr.Y + 240, 320, 200), TopMost = true, ShowInTaskbar = false };
            var bars = typeof(ScreenRecorder).GetField("bar", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            foreach (var c in new[] { new { Name = "area", Area = new Rectangle(scr.X + 260, scr.Y + 200, 640, 360), Nvidia = false, Mic = false },
                                      new { Name = "whole screen beside NVIDIA", Area = scr, Nvidia = true, Mic = true },
                                      new { Name = "whole screen", Area = scr, Nvidia = false, Mic = true } })
            {
                NvidiaRecorder.Pretend = c.Nvidia;
                Settings.RecordMic = c.Mic;
                string v = Path.Combine(od, "pause-" + c.Name.Replace(' ', '-') + ".mp4");
                Ops.TryDelete(v);
                Program.TestResults.Clear();
                mark.BackColor = Color.Red; mark.Show(); Pump(200);
                var rec = new ScreenRecorder(c.Area, v);
                rec.Start(); AfterNotice();
                Pump(1500);
                bool barBefore = bars.GetValue(rec) != null;
                rec.TogglePause();
                bool paused = rec.Paused;
                Pump(700);                                  // the last pictures are being written
                mark.BackColor = Color.Lime; Pump(1500);
                var l1 = rec.Length; Pump(300); bool stands = rec.Length == l1;
                var pb = bars.GetValue(rec) as Form;
                Rectangle barAt = pb == null ? Rectangle.Empty : pb.Bounds;
                if (pb != null) using (var b = new Bitmap(barAt.Width, barAt.Height)) { using (var g = Graphics.FromImage(b)) g.CopyFromScreen(barAt.Location, Point.Empty, b.Size); b.Save(Path.Combine(od, "bar-paused.png"), ImageFormat.Png); }
                mark.BackColor = Color.Blue; Pump(300);
                double asked = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
                rec.TogglePause();
                bool on = !rec.Paused, barAfter = bars.GetValue(rec) != null;
                Pump(1200);
                var all = rec.Length;
                var plist = (System.Collections.IList)typeof(ScreenRecorder).GetField("parts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(rec);
                double began = (double)plist[plist.Count - 1].GetType().GetField("VideoStart").GetValue(plist[plist.Count - 1]);
                rec.Stop();
                string log; int code = Ops.Run(Engines.Ffmpeg, "-hide_banner -i " + Ops.Q(v) + " -f null -", out log);
                string errs; Ops.Run(Engines.Ffmpeg, "-hide_banner -loglevel error -i " + Ops.Q(v) + " -enc_time_base demux -f null -", out errs);
                double len = Seconds(log, "Duration: " + time);
                var spot = Spot(v, new Rectangle(scr.X + 420 - c.Area.X, scr.Y + 320 - c.Area.Y, 40, 40), Path.Combine(od, "spot.raw"));
                int red = spot.Count(q => q.R > 180 && q.G < 80 && q.B < 80), green = spot.Count(q => q.G > 150 && q.R < 120), blue = spot.Count(q => q.B > 180 && q.G < 80 && q.R < 80);
                int inVideo = 0;
                if (c.Area == scr && barAt != Rectangle.Empty) inVideo = Spot(v, new Rectangle(barAt.X - scr.X + 4, barAt.Y - scr.Y + 14, 8, 16), Path.Combine(od, "spot.raw")).Count(q => Near(q, Color.FromArgb(30, 22, 16), 5));
                string sound = "";
                bool soundOk = !c.Mic || !log.Contains("Audio:");
                if (c.Mic && log.Contains("Audio:"))
                {
                    string al; Ops.Run(Engines.Ffmpeg, "-hide_banner -i " + Ops.Q(v) + " -vn -f null -", out al);
                    double a = Seconds(al, "time=" + time);
                    soundOk = Math.Abs(a - len) < 0.3;
                    sound = "  sound " + a.ToString("0.00");
                }
                check("pause: " + c.Name, code == 0 && errs.Trim().Length == 0 && paused && stands && on && red > 0 && blue > 0 && green == 0 && inVideo == 0 && soundOk && Math.Abs(len - all.TotalSeconds) < 0.15 && barBefore == !c.Nvidia && barAt != Rectangle.Empty && barAfter == !c.Nvidia,
                      "red/green/blue " + red + "/" + green + "/" + blue + " of " + spot.Count + "  bar in video " + inVideo + "  shown " + all.TotalSeconds.ToString("0.00") + " s  video " + len.ToString("0.00") + sound +
                      "  goes on after " + (began - asked).ToString("0.00") + " s  " + ScreenRecorder.LastGrabber + (errs.Trim().Length > 0 ? "  " + errs.Trim().Split('\n')[0] : "") + string.Join(" ", Program.TestResults.SelectMany(r => r.Errors)));
            }
            // ended during a pause; and three parts, one of them without sound
            NvidiaRecorder.Pretend = false;
            string v2 = Path.Combine(od, "ended-in-pause.mp4"); Ops.TryDelete(v2);
            var rp = new ScreenRecorder(new Rectangle(scr.X + 260, scr.Y + 200, 640, 360), v2);
            rp.Start(); Pump(800); rp.TogglePause(); Pump(200); rp.TogglePause(); Pump(600); rp.TogglePause(); Pump(900);
            foreach (var f in Directory.GetFiles((string)typeof(ScreenRecorder).GetField("tmpDir", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(rp), "mic1.mkv")) File.WriteAllText(f, "");
            var shown2 = rp.Length;
            rp.Stop();
            string log2, errs2; Ops.Run(Engines.Ffmpeg, "-hide_banner -i " + Ops.Q(v2), out log2);
            Ops.Run(Engines.Ffmpeg, "-hide_banner -loglevel error -i " + Ops.Q(v2) + " -enc_time_base demux -f null -", out errs2);
            check("ended in a pause, one part silent", File.Exists(v2) && errs2.Trim().Length == 0 && log2.Contains("Audio:") && Math.Abs(Seconds(log2, "Duration: " + time) - shown2.TotalSeconds) < 0.15 && !Application.OpenForms.Cast<Form>().Any(f => f is RecordBar || f is RecordOutline),
                  "shown " + shown2.TotalSeconds.ToString("0.00") + "  video " + Seconds(log2, "Duration: " + time).ToString("0.00") + " " + errs2.Trim());
            NvidiaRecorder.Pretend = null;
            mark.Hide();
            TaskbarTest(od, check);
            MotionTest(od, check);

            // 3. the real keys, with the real tray program
            string opened = null;
            ScreenRecorder.Reveal = f => opened = f;
            Settings.VideoDir = Path.Combine(od, "videos"); Settings.ShotDir = Path.Combine(od, "shots"); Settings.RecordMic = true;
            Settings.HotkeyRecord = Settings.HotkeyText = "";
            // not the usual keys: the installed Klementina holds those, and would record
            Settings.HotkeyFull = "Ctrl+Alt+Shift+F8"; Settings.HotkeyStop = "Ctrl+Alt+Shift+F9"; Settings.HotkeyShot = "Ctrl+Alt+Shift+F10";
            Program.App = new App();
            var other = new HotkeyWindow();
            uint stopMods, stopKey;
            Hotkey.Parse(Settings.HotkeyStop, out stopMods, out stopKey);
            Func<bool> altSFree = () => { bool free = other.Register(1, stopMods, stopKey); other.UnregisterAll(); return free; };
            bool freeBefore = altSFree();
            Pump(300);
            double t0 = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
            Press(0x11, 0x12, 0x10, 0x77); Pump(300);
            bool started = ScreenTools.Recording; AfterNotice(); Pump(1000);
            var rk = ScreenTools.Recorder;
            var pl = rk == null ? null : (System.Collections.IList)typeof(ScreenRecorder).GetField("parts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(rk);
            double firstPicture = pl == null || pl.Count == 0 ? -1 : (double)pl[0].GetType().GetField("VideoStart").GetValue(pl[0]) - t0;
            bool heldDuring = !altSFree();
            Press(0x11, 0x12, 0x10, 0x77); Pump(900);
            bool pausedK = rk != null && rk.Paused;
            Press(0x11, 0x12, 0x10, 0x77); Pump(1200);
            bool onK = rk != null && !rk.Paused;
            Press(0x11, 0x12, 0x10, 0x78); Pump(4000);
            check("record key, again, again, stop key", started && pausedK && onK && !ScreenTools.Recording && opened != null && File.Exists(opened), "first picture " + firstPicture.ToString("0.00") + " s after the key  opened " + (opened != null));
            check("stop key only while recording", freeBefore && heldDuring && altSFree(), freeBefore + " " + heldDuring);
            bool picker = false;
            var closer = new Timer { Interval = 100 };
            closer.Tick += (s, e) => { var f = Application.OpenForms.Cast<Form>().FirstOrDefault(x => x is ScreenPicker); if (f != null) { picker = true; closer.Stop(); f.Close(); } };
            closer.Start();
            Press(0x11, 0x12, 0x10, 0x79); Pump(1500);
            closer.Dispose();
            check("screenshot key", picker, "");
            Program.App.ExitThread();
            Program.App = null;
            Pump(200);

            foreach (var lang in new[] { "ar", "en", "de" })
            {
                Settings.Lang = lang;
                using (var h = new HelpForm())
                {
                    h.Show(); Application.DoEvents();
                    using (var b = new Bitmap(h.Width, h.Height)) { h.DrawToBitmap(b, new Rectangle(Point.Empty, h.Size)); b.Save(Path.Combine(od, "help-" + lang + ".png"), ImageFormat.Png); }
                }
                using (var n = new RecordNotice(scr))
                using (var b = new Bitmap(n.Width, n.Height)) { n.Show(); Application.DoEvents(); n.DrawToBitmap(b, new Rectangle(Point.Empty, n.Size)); b.Save(Path.Combine(od, "notice-" + lang + ".png"), ImageFormat.Png); }
            }
            // the bar in every language, one under the other: no text may be cut
            using (var sheet = new Bitmap(520, 44 * S.Languages.Length))
            {
                using (var g = Graphics.FromImage(sheet)) g.Clear(Color.Gray);
                bool fits = true;
                for (int i = 0; i < S.Languages.Length; i++)
                {
                    Settings.Lang = S.Languages[i][0];
                    using (var rb = new RecordBar(new Point(scr.X + 40, scr.Y + 40), false, () => TimeSpan.FromSeconds(754), () => i % 2 == 0, () => { }, () => { }))
                    {
                        rb.Show(); Application.DoEvents();
                        var stopBtn = rb.Controls.OfType<Button>().First(x => !(x is PauseButton));
                        fits &= TextRenderer.MeasureText(stopBtn.Text, stopBtn.Font).Width + 8 <= stopBtn.Width && stopBtn.Right <= rb.Width;
                        rb.DrawToBitmap(sheet, new Rectangle(0, i * 44, rb.Width, rb.Height));
                    }
                }
                sheet.Save(Path.Combine(od, "bars.png"), ImageFormat.Png);
                check("the bar's text fits in every language", fits, "");
            }
            Settings.Lang = "ar";
            using (var ri = Art.RecordingFruit(32, true)) ri.Save(Path.Combine(od, "tray-paused.png"), ImageFormat.Png);
            Console.WriteLine("PASS " + ok + "  FAIL " + bad);
            return bad == 0 ? 0 : 1;
        }

        /// How many of this program's open windows are hidden from recordings.
        static int HiddenWindows()
        {
            int n = 0; uint a;
            foreach (Form f in Application.OpenForms) if (f.IsHandleCreated && GetWindowDisplayAffinity(f.Handle, out a) && a != 0) n++;
            return n;
        }

        static void CodesAndMarks(string dir)
        {
            Func<string, string> read = f => ImageOps.ReadCodes(new List<string> { f }).ClipboardText;
            Func<OpResult> none = () => new OpResult { Quiet = true };
            // a thin row that only looks like a barcode (as a line of writing can) is not read as one
            Try("no false barcode", () => { var s = read(CodePicture(dir, "thin", 8, RotateFlipType.RotateNoneFlipNone)); if (s != "https://example.com/a") throw new Exception("got " + s); return none(); });
            foreach (var turn in new[] { RotateFlipType.RotateNoneFlipNone, RotateFlipType.Rotate90FlipNone, RotateFlipType.Rotate180FlipNone, RotateFlipType.Rotate270FlipNone })
            {
                var way = turn;
                Try("real barcode " + way, () => { var s = read(CodePicture(dir, "tall-" + way, 120, way)); if (!s.Contains("6291041500213")) throw new Exception("got " + s); return none(); });
            }
            // browsers write an accented letter as one span whose accent comes first, raised and without width: مولّداً
            Try("accents stay on their word", () =>
            {
                string stream = "BT /F1 16 Tf 1 0 0 1 300 700 Tm\n" +
                    "/Span <</ActualText <FEFF0627064B>>> BDC 0 4 Td (A) Tj 0 -4 Td (B) Tj EMC\n" +
                    "/Span <</ActualText <FEFF062F>>> BDC 8 0 Td (B) Tj EMC\n" +
                    "/Span <</ActualText <FEFF06440651>>> BDC 8.5 6 Td (A) Tj -.5 -6 Td (B) Tj EMC\n" +
                    "/Span <</ActualText <FEFF0648>>> BDC 8 0 Td (B) Tj EMC\n" +
                    "/Span <</ActualText <FEFF0645>>> BDC 8 0 Td (B) Tj EMC ET";
                string pdf = Path.Combine(dir, "accents.pdf");
                var sb = new StringBuilder("%PDF-1.7\n"); var at = new List<int>();
                foreach (var o in new[] { "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>",
                    "<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>",
                    "<</Length " + stream.Length + ">>\nstream\n" + stream + "\nendstream",
                    "<</Type/Font/Subtype/Type1/BaseFont/Helvetica/FirstChar 65/LastChar 66/Widths[0 500]>>" })
                { at.Add(sb.Length); sb.Append(at.Count + " 0 obj\n" + o + "\nendobj\n"); }
                int xref = sb.Length;
                sb.Append("xref\n0 6\n0000000000 65535 f \n" + string.Concat(at.Select(x => x.ToString("0000000000") + " 00000 n \n")) + "trailer<</Size 6/Root 1 0 R>>\nstartxref\n" + xref + "\n%%EOF\n");
                File.WriteAllText(pdf, sb.ToString(), Encoding.ASCII);
                string text = File.ReadAllText(PdfOps.ToText(pdf, "txt")[0]).Trim();
                if (text != "\u0645\u0648\u0644\u0651\u062F\u0627\u064B") throw new Exception("got " + text);
                return none();
            });
        }

        /// A one-page PDF whose glyphs are put where Word's own PDFs put them: x, y, size, the glyphs from left to right,
        /// extra space after each (optional). Every glyph is half as wide as the size, a space a quarter; the codes are
        /// 1, 2, 3… in order of use, as newer Word does it, and U+E000 stands for the joined lam-alef.
        static string GlyphPdf(string path, params object[][] pieces)
        {
            var codes = new List<char>();
            var c = new StringBuilder("BT\n");
            Func<object, string> num = v => Convert.ToDouble(v).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            foreach (var p in pieces)
            {
                c.Append((p.Length > 4 ? num(p[4]) : "0") + " Tc /F1 " + num(p[2]) + " Tf 1 0 0 1 " + num(p[0]) + " " + num(p[1]) + " Tm <");
                foreach (char ch in (string)p[3])
                {
                    if (!codes.Contains(ch)) codes.Add(ch);
                    c.Append((codes.IndexOf(ch) + 1).ToString("X2"));
                }
                c.Append("> Tj\n");
            }
            c.Append("ET");
            var map = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap 1 begincodespacerange <00> <FF> endcodespacerange " + codes.Count + " beginbfchar\n" +
                string.Concat(codes.Select((ch, i) => "<" + (i + 1).ToString("X2") + "> <" + (ch == '\uE000' ? "06440623" : ((int)ch).ToString("X4")) + ">\n")) + "endbfchar endcmap end end";
            var sb = new StringBuilder("%PDF-1.7\n"); var at = new List<int>();
            foreach (var o in new[] { "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>",
                "<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>",
                "<</Length " + c.Length + ">>\nstream\n" + c + "\nendstream",
                "<</Type/Font/Subtype/TrueType/BaseFont/TimesNewRomanPSMT/FirstChar 1/LastChar " + codes.Count + "/Widths[" + string.Join(" ", codes.Select(ch => ch == ' ' ? "250" : "500")) + "]/ToUnicode 6 0 R>>",
                "<</Length " + map.Length + ">>\nstream\n" + map + "\nendstream" })
            { at.Add(sb.Length); sb.Append(at.Count + " 0 obj\n" + o + "\nendobj\n"); }
            int xref = sb.Length;
            sb.Append("xref\n0 7\n0000000000 65535 f \n" + string.Concat(at.Select(x => x.ToString("0000000000") + " 00000 n \n")) + "trailer<</Size 7/Root 1 0 R>>\nstartxref\n" + xref + "\n%%EOF\n");
            File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
            return path;
        }

        /// How a PDF comes out in Word, on made-up lines built like those of real university activities.
        static void WordCopies(string dir)
        {
            Func<OpResult> none = () => new OpResult { Quiet = true };
            Func<string, string> flip = t => new string(t.Reverse().ToArray());      // Arabic as it stands on the page, left to right
            Func<string, PdfText.ExactPage> page = f => PdfText.ReadExact(f, f + ".notext.pdf")[0];
            Func<PdfText.ExactLine, string> text = l => string.Concat(l.Runs.Select(r => r.Text));
            Func<string, string> xml = f =>
            {
                using (var z = System.IO.Compression.ZipFile.OpenRead(PdfOps.ToText(f, "docx")[0]))
                using (var r = new StreamReader(z.GetEntry("word/document.xml").Open())) return r.ReadToEnd();
            };
            Action<string, string> same = (got, want) => { if (got != want) throw new Exception("got [" + got + "] instead of [" + want + "]"); };

            Try("word: dates and numbers keep their order", () =>
            {
                string f = GlyphPdf(Path.Combine(dir, "date.pdf"), new object[] { 200, 700, 12, "694.4 nm 2026/12/18 " + flip("موعد") });
                same(text(page(f).Lines.Single()), "موعد 694.4 nm 2026/12/18");
                string x = xml(f);
                foreach (System.Text.RegularExpressions.Match r in System.Text.RegularExpressions.Regex.Matches(x, "<w:r>.*?</w:r>"))
                    if (r.Value.Contains("<w:rtl/>") && r.Value.Contains("/12") || !r.Value.Contains("<w:rtl/>") && r.Value.Any(ch => ch >= 0x600 && ch < 0x700)) throw new Exception("direction of " + r.Value);
                if (x.Contains("fitText")) throw new Exception("fit text cuts the last letter off its word");
                return none();
            });
            Try("word: final lam stays a lam", () =>
            {
                string f = GlyphPdf(Path.Combine(dir, "lam.pdf"), new object[] { 200, 700, 12, flip("ا\uE000ل") + " " + flip("السؤال") });
                same(text(page(f).Lines.Single()), "السؤال الأل");
                return none();
            });
            Try("word: a stray space on a bracket is no space", () =>
            {
                string f = GlyphPdf(Path.Combine(dir, "stray.pdf"), new object[] { 200, 700, 12, ")", -6 }, new object[] { 200, 700, 12, " ", 0 },
                                    new object[] { 206, 700, 12, "6131(1329 " + flip("رقم") });
                same(text(page(f).Lines.Single()), "رقم 1329(6131)");
                return none();
            });
            Try("word: brackets around Latin letters", () =>
            {
                same(text(page(GlyphPdf(Path.Combine(dir, "br1.pdf"), new object[] { 200, 700, 12, flip("إلى") + " (A) " + flip("من") })).Lines.Single()), "من (A) إلى");
                same(text(page(GlyphPdf(Path.Combine(dir, "br2.pdf"), new object[] { 200, 700, 12, flip("علما") + " (" + flip("بدلالة") })).Lines.Single()), "بدلالة) علما");
                return none();
            });
            Try("word: a word in two places", () =>
            {
                // read "زاويةq = 30 مع": the q stands at the far end of the formula
                var l = page(GlyphPdf(Path.Combine(dir, "split.pdf"), new object[] { 200, 700, 12, flip("مع") + " q = 30" + flip("زاوية") })).Lines.Single();
                same(text(l), "زاويةq = 30 مع");
                if (Math.Abs(l.Widths[0] - 36) > 1 || l.Widths.Count != 7) throw new Exception(string.Join(" ", l.Widths));
                return none();
            });
            Try("word: a header's columns don't push each other", () =>
            {
                string f = GlyphPdf(Path.Combine(dir, "band.pdf"), new object[] { 450, 700, 12, flip("المقرر") }, new object[] { 450, 686, 12, flip("الشعبة") }, new object[] { 450, 672, 12, flip("العدد") },
                                    new object[] { 260, 696, 11, flip("جامعة") }, new object[] { 260, 683, 11, flip("الواجب") }, new object[] { 260, 670, 11, flip("الفصل") });
                string x = xml(f);
                int rows = System.Text.RegularExpressions.Regex.Matches(x, "<w:tr>").Count, cells = System.Text.RegularExpressions.Regex.Matches(x, "<w:tc>").Count;
                if (rows != 1 || cells != 2) throw new Exception(rows + " rows, " + cells + " cells");
                return none();
            });
            Try("word: text over an arrow stays a picture", () =>
            {
                string f = GlyphPdf(Path.Combine(dir, "arrow.pdf"), new object[] { 200, 700, 12, "(A)" }, new object[] { 220, 700, 12, "\u2192\u2192\u2192\u2192" }, new object[] { 224, 706, 7, "KOH" }, new object[] { 246, 700, 12, "(B)" },
                                    new object[] { 200, 600, 12, "plain words here" });
                var p = page(f);
                if (p.Drawn.Count == 0 || p.Lines.Any(l => text(l).Contains("KOH")) || !p.Lines.Any(l => text(l) == "plain words here")) throw new Exception(p.Drawn.Count + " drawn; " + string.Join(" | ", p.Lines.Select(text)));
                return none();
            });
            Try("word: a photo page is not empty", () =>
            {
                string pic = Path.Combine(dir, "photo.jpg");
                using (var b = new Bitmap(600, 400))
                using (var g = Graphics.FromImage(b))
                using (var br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 600, 400), Color.SkyBlue, Color.DarkOrange, 30f)) { g.FillRectangle(br, 0, 0, 600, 400); b.Save(pic, ImageFormat.Jpeg); }
                string x = xml(ImageOps.CombinePdf(new List<string> { pic }).Outputs[0]);
                if (!x.Contains("<w:drawing>")) throw new Exception("the photo is gone");
                return none();
            });
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmFlush();

        [STAThread]
        static int Main(string[] args)
        {
            // in tests, UI errors must surface as exceptions, never as dialogs on the user's screen
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            if (args[0] == "--tray-test") // an icon Windows has lost: refused before, taken again after
            {
                using (var icon = new NotifyIcon { Icon = SystemIcons.Information, Text = "Klementina test", Visible = true })
                {
                    Pump(500);
                    bool fresh = TrayHealth.Alive(icon);
                    TrayHealth.Lose(icon); Pump(300);
                    bool lost = !TrayHealth.Alive(icon);
                    icon.Text = "still lost";                     // what the app did until now: nothing notices
                    bool stays = !TrayHealth.Alive(icon);
                    bool cured = TrayHealth.Ensure(icon) && TrayHealth.Alive(icon);
                    bool shown = false; icon.BalloonTipShown += (s, e) => shown = true;
                    icon.ShowBalloonTip(3000, "Klementina", "تجربة الإشعار بعد التصليح", ToolTipIcon.None);
                    Pump(2500);
                    Console.WriteLine("fresh " + fresh + "  lost " + lost + "  stays lost " + stays + "  cured " + cured + "  notification shown " + shown);
                    return fresh && lost && stays && cured && shown ? 0 : 1;
                }
            }
            if (args[0] == "--can-heic") { Engines.AnswerHeic(); return 0; }
            if (args[0] == "--sel") // print what ExplorerSel sees for every Explorer window and the desktop
            {
                Native.EnumWindowsAll(h =>
                {
                    string cls = Native.ClassOf(h);
                    if (cls == "CabinetWClass" || cls == "Progman" || cls == "WorkerW")
                    {
                        var sel = ExplorerSel.Of(h);
                        if (cls != "WorkerW" || sel.Count > 0) Console.WriteLine(cls + " " + h + " -> " + sel.Count + ": " + string.Join(" | ", sel));
                    }
                });
                Console.WriteLine("foreground: " + Native.ClassOf(Native.GetAncestor(Native.GetForegroundWindow(), Native.GA_ROOT)));
                return 0;
            }
            if (args[0] == "--lang-shots") // --lang-shots <image> <out dir>: settings window and tools wheel in every language
            {
                Settings.Load(); Engines.Refresh();
                Directory.CreateDirectory(args[2]);
                var w = new WheelForm();
                foreach (var l in S.Languages)
                {
                    Shot(w, args[2], "wheel-" + l[0], l[0], WheelKind.Tools, new List<string> { args[1] }, 2);
                    var sf = new SettingsForm();
                    sf.Show(); Application.DoEvents();
                    using (var b = new Bitmap(sf.Width, sf.Height)) { sf.DrawToBitmap(b, new Rectangle(0, 0, sf.Width, sf.Height)); b.Save(Path.Combine(args[2], "settings-" + l[0] + ".png"), ImageFormat.Png); }
                    sf.Close();
                    Console.WriteLine(l[0] + ": " + S.T("set_title") + " | " + S.T("compress") + " | " + Ops.Suffix("compressed"));
                }
                return 0;
            }
            if (args[0] == "--settings-shot") // render the settings window to a PNG  [scale] [language]
            {
                Settings.Load(); Engines.Refresh();
                if (args.Length > 2) SettingsForm.TestScale = float.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
                if (args.Length > 3) Settings.Lang = args[3];
                var f = new SettingsForm();
                f.Show(); Application.DoEvents();
                using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(args[1], ImageFormat.Png); }
                f.Close();
                return 0;
            }
            if (args[0] == "--screen-settings-shot") // render the recording & shortcuts window to a PNG  [scale] [language]
            {
                Settings.Load(); Engines.Refresh();
                if (args.Length > 2) SettingsForm.TestScale = float.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
                if (args.Length > 3) Settings.Lang = args[3];
                var f = new ScreenSettingsForm();
                f.Show(); Application.DoEvents();
                using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(args[1], ImageFormat.Png); }
                f.Close();
                return 0;
            }
            if (args[0] == "--hotkeybox-test") // real key presses into a shortcut box
            {
                Settings.Load();
                var f = new Form { Width = 400, Height = 200, StartPosition = FormStartPosition.CenterScreen, TopMost = true };
                var first = new Button { Text = "x", Location = new Point(10, 10) };
                var box = new HotkeyBox { Location = new Point(10, 60), Width = 200, Value = "Ctrl+Alt+S" };
                var after = new Button { Text = "y", Location = new Point(10, 110) };
                f.Controls.AddRange(new Control[] { first, box, after });
                int capturing = 0;
                HotkeyBox.Capturing += on => capturing += on ? 1 : -1;
                f.Show(); Application.DoEvents();
                Ui.ForceForeground(f.Handle); box.Focus(); Application.DoEvents();
                Action<byte, bool> key = (vk, up) => keybd_event(vk, 0, up ? 2u : 0u, UIntPtr.Zero);
                Action pump = () => { for (int i = 0; i < 20; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(15); } };
                bool listened = capturing == 1;
                key(0x11, false); key(0x10, false); key((byte)'K', false); key((byte)'K', true); key(0x10, true); key(0x11, true); pump();
                string got1 = box.Value; bool left = !box.Focused && capturing == 0;
                box.Focus(); pump();
                key((byte)'K', false); key((byte)'K', true); pump();          // a letter alone is refused
                string got2 = box.Value, shown2 = box.Text;
                key(0x77, false); key(0x77, true); pump();                    // F8 alone is fine
                string got3 = box.Value;
                box.Focus(); pump();
                key(0x08, false); key(0x08, true); pump();                    // Backspace clears
                string got4 = box.Value;
                f.Close(); pump();
                Console.WriteLine("listened=" + listened + " ctrl+shift+k=" + got1 + " moved-on=" + left + " letter-alone=" + got2 + " (" + shown2 + ") F8=" + got3 + " backspace='" + got4 + "' capturing-after-close=" + capturing);
                bool pass = listened && got1 == "Ctrl+Shift+K" && left && got2 == "Ctrl+Shift+K" && got3 == "F8" && got4 == "" && capturing == 0;
                Console.WriteLine(pass ? "PASS hotkeybox" : "FAIL hotkeybox");
                return pass ? 0 : 1;
            }
            if (args[0] == "--record") // --record <out mp4> <seconds> <fps> <mic 0|1> [x y w h]: one real recording
            {
                Settings.Load(); Engines.Refresh(); Native.MakeDpiAware();
                Settings.RecordFps = int.Parse(args[3]); Settings.RecordMic = args[4] == "1"; Settings.RecordQuality = "high"; Settings.RecordHeight = 0;
                var where = args.Length > 8 ? new Rectangle(int.Parse(args[5]), int.Parse(args[6]), int.Parse(args[7]), int.Parse(args[8])) : Screen.PrimaryScreen.Bounds;
                Ops.TryDelete(args[1]);
                var rc = new ScreenRecorder(where, args[1]);
                rc.Start();
                AfterNotice();
                var rsw = System.Diagnostics.Stopwatch.StartNew();
                while (rsw.Elapsed.TotalSeconds < double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture)) { Application.DoEvents(); System.Threading.Thread.Sleep(10); }
                rc.Stop();
                foreach (var tr in Program.TestResults) foreach (var er in tr.Errors) Console.WriteLine("ERR " + er);
                Console.WriteLine(ScreenRecorder.LastGrabber + " " + ScreenRecorder.LastMessage);
                return 0;
            }
            if (args[0] == "--halo-test") // --halo-test <out dir>: record around the pointer with the yellow circle and click rings
            {
                Settings.Load(); Engines.Refresh(); Native.MakeDpiAware();
                string od = args[1]; Directory.CreateDirectory(od);
                Settings.RecordHalo = true; Settings.RecordClicks = true; Settings.RecordCursor = false;
                Settings.RecordFps = 60; Settings.RecordQuality = "small"; Settings.RecordMic = false;
                var scr = Screen.PrimaryScreen.Bounds;
                var cur = new Point(scr.Left + 400, scr.Top + 300);
                CursorHalo.TestAt = cur;
                var area = new Rectangle(Math.Max(scr.Left, Math.Min(scr.Right - 320, cur.X - 160)), Math.Max(scr.Top, Math.Min(scr.Bottom - 180, cur.Y - 90)), 320, 180);
                string video = Path.Combine(od, "halo.mp4");
                Ops.TryDelete(video);
                var rec = new ScreenRecorder(area, video);
                rec.Start();
                var haloField = typeof(ScreenRecorder).GetField("halo", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var plain = new Bitmap(area.Width, area.Height);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long nextClick = 300;
                while (sw.ElapsedMilliseconds < 2600)
                {
                    if (sw.ElapsedMilliseconds > nextClick) { var h = haloField.GetValue(rec) as CursorHalo; if (h != null) h.TestClick(nextClick % 600 == 0); nextClick += 300; }
                    if (sw.ElapsedMilliseconds > 1500 && sw.ElapsedMilliseconds < 1560)
                    {
                        using (var g = Graphics.FromImage(plain)) g.CopyFromScreen(area.Location, Point.Empty, area.Size);   // without the layered circle
                        using (var withLayers = new Bitmap(area.Width, area.Height))
                        {
                            GrabWithLayers(withLayers, area.Location);
                            withLayers.Save(Path.Combine(od, "halo-captureblt.png"), ImageFormat.Png);
                        }
                        var hh = haloField.GetValue(rec) as CursorHalo;
                        Console.WriteLine("halo: " + (hh == null ? "none" : hh.Visible + " " + hh.Bounds + " cursor " + Cursor.Position));
                    }
                    Application.DoEvents(); System.Threading.Thread.Sleep(10);
                }
                rec.Stop();
                var wait = System.Diagnostics.Stopwatch.StartNew();
                while (!File.Exists(video) && wait.ElapsedMilliseconds < 20000) { Application.DoEvents(); System.Threading.Thread.Sleep(50); }
                System.Threading.Thread.Sleep(500);
                string probe; Ops.Run(Engines.Ffmpeg, "-hide_banner -i " + Ops.Q(video), out probe);
                string frame = Path.Combine(od, "halo-frame.png");
                string flog; Ops.Run(Engines.Ffmpeg, "-hide_banner -loglevel error -y -ss 1.5 -i " + Ops.Q(video) + " -frames:v 1 " + Ops.Q(frame), out flog);
                plain.Save(Path.Combine(od, "halo-plain.png"), ImageFormat.Png);
                Func<Bitmap, double> yellow = b =>   // strongly yellow pixels around the spot where the circle is
                {
                    int n = 0, cx = cur.X - area.X, cy = cur.Y - area.Y;
                    for (int y = Math.Max(0, cy - 30); y < Math.Min(b.Height, cy + 30); y++)
                        for (int x = Math.Max(0, cx - 30); x < Math.Min(b.Width, cx + 30); x++)
                        {
                            var c = b.GetPixel(x, y);
                            if (c.R > 170 && c.G > 130 && c.B < 100) n++;
                        }
                    return n;
                };
                double withHalo = 0, without = yellow(plain);
                if (File.Exists(frame)) using (var fb = new Bitmap(frame)) withHalo = yellow(fb);
                Console.WriteLine("video " + (File.Exists(video) ? Ops.Size(new FileInfo(video).Length) : "missing") + "  60fps=" + probe.Contains("60 tbr") + "  yellow: with " + withHalo.ToString("0") + " / without " + without.ToString("0"));
                bool pass = File.Exists(video) && probe.Contains("60 tbr") && withHalo > 60;
                Console.WriteLine(pass ? "PASS halo" : "FAIL halo");
                return pass ? 0 : 1;
            }
            if (args[0] == "--codes-marks") // --codes-marks <dir>: barcodes in pictures, Arabic letters with accents in a PDF
            {
                Settings.Load(); Engines.Refresh(); Directory.CreateDirectory(args[1]);
                CodesAndMarks(args[1]);
                Console.WriteLine(log);
                Console.WriteLine("PASS " + pass + "  FAIL " + fail);
                return fail;
            }
            if (args[0] == "--word-copies") // --word-copies <dir>: what a PDF looks like in Word, on made-up PDFs
            {
                Settings.Load(); Engines.Refresh(); Directory.CreateDirectory(args[1]);
                WordCopies(args[1]);
                Console.WriteLine(log);
                Console.WriteLine("PASS " + pass + "  FAIL " + fail);
                return fail;
            }
            if (args[0] == "--help-shot") // render the help window to a PNG  [language]
            {
                Settings.Load();
                if (args.Length > 2) Settings.Lang = args[2];
                var f = new HelpForm();
                f.Show(); Application.DoEvents();
                using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(args[1], ImageFormat.Png); }
                f.Close();
                return 0;
            }
            if (args[0] == "--baselines") // --baselines <pdf> <out txt>: every text line of page 1 with its baseline and edges
            {
                Engines.Refresh();
                var pages = PdfText.ReadExact(args[1], Path.Combine(Path.GetTempPath(), "kl-baselines-notext.pdf"));
                var p0 = pages[0];
                var sbx = new System.Text.StringBuilder();
                int[] fitx;
                foreach (var l in p0.Lines.OrderByDescending(l => l.Baseline))
                    sbx.AppendLine(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:F1}	{1:F1}	{2:F1}	{3:F1}	{4}	{5:F1}	{6}",
                        p0.Y0 + p0.Height - l.Baseline, l.Left - p0.X0, l.Right - p0.X0, l.Size, string.Concat(l.Runs.Select(r => r.Text)),
                        l.Runs.Sum(r => DocxWriter.WordPt(r, "Arial", l.Rtl)), DocxWriter.FitLine(l, "Arial", out fitx)));
                File.WriteAllText(args[2], sbx.ToString(), System.Text.Encoding.UTF8);
                return 0;
            }
            if (args[0] == "--to-docx") // --to-docx <pdf>: PDF → Word (exact copy), output next to the PDF
            {
                Settings.Load(); Engines.Refresh();
                foreach (var o in PdfOps.ToText(args[1], "docx")) Console.WriteLine(o);
                return 0;
            }
            if (args[0] == "--convert-all") // --convert-all <file>...: every format on the Convert wheel, outputs next to each file
            {
                Settings.Load(); Settings.Lang = "ar"; Engines.Refresh();
                for (int i = 1; i < args.Length; i++)
                {
                    string f = args[i];
                    foreach (var it in Catalog.Build(WheelKind.Convert, new List<string> { f }).Where(x => x.IsFormat))
                    {
                        if (it.Need != null && !Engines.Has(it.Need)) { Console.WriteLine("skip " + Path.GetFileName(f) + " -> " + it.Label); continue; }
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        try
                        {
                            var r = it.Run(new List<string> { f });
                            Console.WriteLine((r.Errors.Count == 0 && r.Outputs.Count > 0 ? "ok   " : "FAIL ") + Path.GetFileName(f) + " -> " + it.Label + " : " +
                                string.Join(" | ", r.Outputs.Select(o => Path.GetFileName(o) + " (" + Ops.Size(Ops.SizeOf(o)) + ")")) + " " + sw.Elapsed.TotalSeconds.ToString("0.0") + "s" +
                                (r.Errors.Count > 0 ? "  ERR: " + string.Join("; ", r.Errors) : ""));
                        }
                        catch (Exception ex) { Console.WriteLine("FAIL " + Path.GetFileName(f) + " -> " + it.Label + " EXC: " + Ops.Clean(ex)); }
                    }
                }
                return 0;
            }
            if (args[0] == "--record-tests") return RecordTests(args[1]); // --record-tests <out dir>: one-key recording, pausing, shortcuts (takes the screen for a minute)
            if (args[0] == "--motion-test") // --motion-test <out dir>: five seconds of recording, nothing else
            {
                Settings.Load(); Settings.Lang = "ar"; Settings.RecordHeight = 0; Settings.RecordFps = 240; Engines.Refresh(); Native.MakeDpiAware();
                Directory.CreateDirectory(args[1]);
                int failed = 0;
                MotionTest(args[1], (name, pass, info) => { if (!pass) failed++; Console.WriteLine((pass ? "ok   " : "FAIL ") + name + "  " + info); });
                return failed;
            }
            if (args[0] == "--taskbar-test")
            {
                Settings.Load(); Settings.Lang = "ar"; Settings.RecordMic = false; Settings.RecordHeight = 0; Engines.Refresh(); Native.MakeDpiAware();
                Directory.CreateDirectory(args[1]);
                int failed = 0;
                Action<string, bool, string> say = (name, pass, info) => { if (!pass) failed++; Console.WriteLine((pass ? "ok   " : "FAIL ") + name + "  " + info); Console.Out.Flush(); };
                TaskbarTest(args[1], say);
                StuckTest(args[1], say);
                Native.TerminateProcess(Native.GetCurrentProcess(), (uint)failed);      // the clean-up may be stuck
            }
            if (args[0] == "--screen-tests") // --screen-tests <out dir> <pdf>: picker, OCR, recording, PDF lock, update check
            {
                Settings.Load(); Settings.Lang = "ar"; Engines.Refresh(); Native.MakeDpiAware();
                string od = args[1]; Directory.CreateDirectory(od);
                int ok = 0, bad = 0;
                Action<string, bool, string> check = (name, pass, info) => { if (pass) ok++; else bad++; Console.WriteLine((pass ? "ok   " : "FAIL ") + name + "  " + info); };

                // 1. picker: drag an area, and paint it
                var picker = new ScreenPicker(false);
                picker.Show(); Application.DoEvents();
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                Action<string, MouseEventArgs> fire = (m, e) => typeof(ScreenPicker).GetMethod(m, flags).Invoke(picker, new object[] { e });
                fire("OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, 100, 100, 0));
                fire("OnMouseMove", new MouseEventArgs(MouseButtons.Left, 0, 500, 360, 0));
                Application.DoEvents();
                using (var b = new Bitmap(picker.ClientSize.Width, picker.ClientSize.Height)) { picker.DrawToBitmap(b, new Rectangle(Point.Empty, b.Size)); b.Save(Path.Combine(od, "picker.png"), ImageFormat.Png); }
                fire("OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, 500, 360, 0));
                var res = picker.Picked;
                check("picker drag", res != null && res.ImageRect == new Rectangle(100, 100, 400, 260), res == null ? "null" : res.ImageRect.ToString());
                if (res != null) res.Frozen.Dispose();

                // 2. OCR: Arabic and English text drawn into a picture
                string img = Path.Combine(od, "ocr.png");
                using (var b = new Bitmap(900, 220))
                using (var g = Graphics.FromImage(b))
                {
                    g.Clear(Color.White);
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                    var sf = new StringFormat(StringFormatFlags.DirectionRightToLeft);
                    g.DrawString("جامعة القدس المفتوحة 2026", new Font("Arial", 28), Brushes.Black, new RectangleF(20, 20, 860, 60), sf);
                    g.DrawString("Klementina converts files offline", new Font("Arial", 26), Brushes.Black, 20, 120);
                    b.Save(img, ImageFormat.Png);
                }
                string text = PdfOps.OcrText(img);
                File.WriteAllText(Path.Combine(od, "ocr.txt"), text, new UTF8Encoding(false));
                check("ocr arabic", text.Contains("جامعة القدس المفتوحة"), "");
                check("ocr english", text.Contains("Klementina converts files offline"), "");

                // 2b. commands, a path and a mixed line, as small as on the screen: letters taken for Arabic digits must not turn the line round
                foreach (var t in new[] { "shutdown /r /fw /t 1", @"C:\Windows\System32", "اكتب الأمر ipconfig /all ثم اضغط Enter" })
                {
                    bool rtl = t[0] > 0x600;
                    var how = TextFormatFlags.NoPrefix | (rtl ? TextFormatFlags.RightToLeft : 0);
                    string line = Path.Combine(od, "ocr-line.png");
                    using (var f = new Font("Segoe UI", 9f))
                    {
                        var size = TextRenderer.MeasureText(t, f, new Size(3000, 100), how);
                        using (var b = new Bitmap(size.Width + 12, size.Height + 12))
                        using (var big = new Bitmap(b.Width * 2, b.Height * 2))
                        {
                            using (var g = Graphics.FromImage(b)) { g.Clear(Color.White); TextRenderer.DrawText(g, t, f, new Rectangle(6, 6, size.Width, size.Height), Color.Black, Color.White, how); }
                            using (var g = Graphics.FromImage(big)) { g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; g.DrawImage(b, 0, 0, big.Width, big.Height); }
                            big.Save(line, ImageFormat.Png);
                        }
                    }
                    string got = PdfOps.OcrText(line);
                    check("ocr line " + t, got == t, got);
                }

                // 3. recording: 3 seconds of a corner of the screen, with the bar and outline
                string video = Path.Combine(od, "rec.mp4");
                Ops.TryDelete(video);
                var rec = new ScreenRecorder(new Rectangle(0, 0, 640, 360), video);
                rec.Start();
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 3500) { Application.DoEvents(); System.Threading.Thread.Sleep(30); }
                rec.Stop();
                string probe; Ops.Run(Engines.Ffmpeg, "-hide_banner -i " + Ops.Q(video), out probe);
                check("recording", File.Exists(video) && new FileInfo(video).Length > 10000 && probe.Contains("640x360"),
                      (File.Exists(video) ? Ops.Size(new FileInfo(video).Length) : "missing") + "  audio=" + probe.Contains("Audio:") + "  " + ScreenRecorder.LastMessage);

                // 3b. windows hidden from recordings end NVIDIA's own recording: none beside an area, none next to NVIDIA
                var full = Screen.PrimaryScreen.Bounds;
                foreach (var c in new[] { new { Name = "area", Area = new Rectangle(300, 200, 640, 360), Nvidia = false, Bar = true, Hidden = 0 },
                                          new { Name = "whole screen", Area = full, Nvidia = false, Bar = true, Hidden = 1 },
                                          new { Name = "whole screen beside NVIDIA", Area = full, Nvidia = true, Bar = false, Hidden = 0 } })
                {
                    if (Screen.AllScreens.Length > 1 && c.Area == full) continue;
                    NvidiaRecorder.Pretend = c.Nvidia;
                    string v2 = Path.Combine(od, "beside-" + c.Name.Replace(' ', '-') + ".mp4");
                    Ops.TryDelete(v2);
                    var r2 = new ScreenRecorder(c.Area, v2);
                    r2.Start();
                    int hidden = 0; bool barSeen = false, noticeSeen = false;
                    sw.Restart();
                    while (sw.ElapsedMilliseconds < 5000)
                    {
                        Application.DoEvents(); System.Threading.Thread.Sleep(20);
                        hidden = Math.Max(hidden, HiddenWindows());
                        foreach (Form f in Application.OpenForms) { barSeen |= f is RecordBar; noticeSeen |= f is RecordNotice; }
                    }
                    r2.Stop();
                    NvidiaRecorder.Pretend = null;
                    double dark = 0;
                    if (!c.Bar && File.Exists(v2))   // the first picture: the notice's own colour where it stood
                    {
                        string first = Path.Combine(od, "first.png"), fl;
                        Ops.Run(Engines.Ffmpeg, "-hide_banner -loglevel error -y -i " + Ops.Q(v2) + " -frames:v 1 " + Ops.Q(first), out fl);
                        using (var fb = new Bitmap(first))
                            for (int x = -60; x < 60; x++) { var q = fb.GetPixel(fb.Width / 2 + x, 24 + 6); if (Math.Abs(q.R - 30) < 5 && Math.Abs(q.G - 22) < 5 && Math.Abs(q.B - 16) < 5) dark++; }
                    }
                    check("recording windows: " + c.Name, dark < 20 && hidden == c.Hidden && barSeen == c.Bar && noticeSeen == !c.Bar && File.Exists(v2),
                          "hidden=" + hidden + " bar=" + barSeen + " notice=" + noticeSeen + " in video=" + dark + " " + ScreenRecorder.LastMessage);
                }
                NvidiaRecorder.Pretend = true;
                bool ended = false;
                var r3 = new ScreenRecorder(full, Path.Combine(od, "never.mp4"));
                r3.Finished += () => ended = true;
                r3.Start(); Application.DoEvents(); r3.Stop(); Application.DoEvents();
                NvidiaRecorder.Pretend = null;
                check("stopped during the notice", ended && !File.Exists(Path.Combine(od, "never.mp4")) && !Application.OpenForms.Cast<Form>().Any(f => f is RecordNotice || f is RecordOutline), "");
                foreach (var lang in new[] { "ar", "en" })
                {
                    Settings.Lang = lang;
                    using (var n = new RecordNotice(full))
                    {
                        n.Show(); Application.DoEvents();
                        using (var b = new Bitmap(n.Width, n.Height)) { n.DrawToBitmap(b, new Rectangle(Point.Empty, n.Size)); b.Save(Path.Combine(od, "notice-" + lang + ".png"), ImageFormat.Png); }
                    }
                }
                Settings.Lang = "ar";
                using (var ri = Art.RecordingFruit(32)) ri.Save(Path.Combine(od, "tray-recording.png"), ImageFormat.Png);

                // 4. PDF lock / unlock
                string pdf = Path.Combine(od, "lock-test.pdf");
                File.Copy(args[2], pdf, true);
                string locked = PdfTools.Lock(pdf, "s3cret كلمة");
                string qlog; int code = Ops.Run(Engines.Qpdf, "--requires-password " + Ops.Q(locked), out qlog);
                check("pdf locked", code == 0, "exit " + code);
                bool wrongRefused = false;
                try { PdfTools.Unlock(locked, "nope"); } catch (Exception ex) { wrongRefused = ex.Message == S.T("wrong_password"); }
                check("wrong password refused", wrongRefused, "");
                string open = PdfTools.Unlock(locked, "s3cret كلمة");
                code = Ops.Run(Engines.Qpdf, "--requires-password " + Ops.Q(open), out qlog);
                check("pdf unlocked", code == 2, "exit " + code);

                // 5. update check
                string tag, page;
                bool reached = UpdateCheck.Latest(out tag, out page);
                check("update check reaches GitHub", reached, "tag=" + (tag ?? "(none with installer)"));
                check("version compare", UpdateCheck.IsNewer("v99.0.0") && !UpdateCheck.IsNewer("v1.0.0"), "");

                // 6. empty wheel offers the screen tools and the settings
                var items = Catalog.Build(WheelKind.Convert, new List<string>());
                check("empty wheel", items.Count == 4 && items[3].Label == S.T("tray_settings"), string.Join(", ", items.Select(i => i.Label)));
                foreach (var lang in new[] { "ar", "en" })
                {
                    Settings.Lang = lang;
                    var w = new WheelForm();
                    w.Present(WheelKind.Convert, new List<string>(), new Point(400, 400), true);
                    using (var bmp = w.Snapshot())
                    using (var bg = new Bitmap(bmp.Width, bmp.Height))
                    {
                        using (var g = Graphics.FromImage(bg)) { g.Clear(Color.FromArgb(70, 90, 120)); g.DrawImage(bmp, 0, 0); }
                        bg.Save(Path.Combine(od, "empty-wheel-" + lang + ".png"), ImageFormat.Png);
                    }
                    w.Dismiss(); w.Dispose();
                    var sfm = new SettingsForm();
                    sfm.Show(); Application.DoEvents();
                    using (var b = new Bitmap(sfm.Width, sfm.Height)) { sfm.DrawToBitmap(b, new Rectangle(0, 0, sfm.Width, sfm.Height)); b.Save(Path.Combine(od, "settings-" + lang + ".png"), ImageFormat.Png); }
                    sfm.Close();
                }
                // 7. shortcuts written as text
                uint hm, hv;
                check("hotkey parse", Hotkey.Parse("Ctrl+Alt+Z", out hm, out hv) && hm == 3 && hv == 'Z', hm + " " + hv);
                check("hotkey parse F key", Hotkey.Parse("Win+Shift+F9", out hm, out hv) && hm == (Hotkey.ModWin | Hotkey.ModShift) && hv == (uint)Keys.F9, hm + " " + hv);
                check("hotkey parse plus", Hotkey.Parse("Ctrl++", out hm, out hv) && hm == Hotkey.ModCtrl && hv == (uint)Keys.Oemplus, hm + " " + hv);
                check("hotkey refuse", !Hotkey.Parse("Foo+Z", out hm, out hv) && !Hotkey.Parse("Ctrl+Alt", out hm, out hv) && Hotkey.Valid(""), "");
                check("hotkey same", Hotkey.Same("alt+ctrl+z", "Ctrl+Alt+Z") && !Hotkey.Same("Ctrl+Alt+Z", "Ctrl+Shift+Z"), "");
                check("hotkey format", Hotkey.Format(true, false, true, false, Keys.D5) == "Ctrl+Shift+5", Hotkey.Format(true, false, true, false, Keys.D5));

                // 8. video size: the screen's own, never above 4K, or a chosen height
                var s4 = ScreenRecorder.OutputSize(new Size(5120, 2880), 0);
                var s7 = ScreenRecorder.OutputSize(new Size(1920, 1080), 720);
                var s0 = ScreenRecorder.OutputSize(new Size(642, 362), 1080);
                check("video size", s4 == new Size(3840, 2160) && s7 == new Size(1280, 720) && s0 == new Size(642, 362), s4 + " " + s7 + " " + s0);

                // 9. the texts follow the chosen shortcuts
                string oldShot = Settings.HotkeyShot, oldWheel = Settings.HotkeyWheel;
                Settings.HotkeyShot = "Ctrl+Shift+F1"; Settings.HotkeyWheel = "Win+Q";
                string hm1 = S.T("help_more"), sk = S.T("set_screen_keys");
                check("texts follow shortcuts", hm1.Contains("Ctrl+Shift+F1") && !hm1.Contains("Ctrl+Alt+S") && hm1.Contains("Win+Q") && hm1.Contains("Alt+Shift+Q") &&
                      sk.Contains("Alt+F8 / Ctrl+Shift+F1"), sk);
                Settings.HotkeyShot = oldShot; Settings.HotkeyWheel = oldWheel;

                // 10. a fast recording with the microphone, while something moves: count the pictures that really differ (a
                // still screen hid a recording that froze twice a second behind its 240 fps)
                Settings.RecordFps = 320; Settings.RecordMic = true; Settings.RecordQuality = "medium"; Settings.RecordHeight = 0;
                string fastVideo = Path.Combine(od, "rec-fast.mp4");
                Ops.TryDelete(fastVideo);
                var scrb = Screen.PrimaryScreen.Bounds;
                int hz = ScreenRecorder.RefreshRate(scrb), want = ScreenRecorder.FramesFor(320, hz);
                var mover = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(scrb.X, scrb.Y, 400, 60), TopMost = true, ShowInTaskbar = false, BackColor = Color.Black };
                mover.Show();
                var rec2 = new ScreenRecorder(scrb, fastVideo);
                rec2.Start();
                AfterNotice();
                sw = System.Diagnostics.Stopwatch.StartNew();
                int step = 0;
                using (var mg = mover.CreateGraphics())
                    while (sw.ElapsedMilliseconds < 3500)
                    {
                        mg.FillRectangle(Brushes.Black, step % 360, 10, 40, 40);
                        step += 4;
                        mg.FillRectangle(Brushes.White, step % 360, 10, 40, 40);
                        DwmFlush();
                        if (step % 40 == 0) Application.DoEvents();
                    }
                rec2.Stop();
                mover.Close();
                string probe2; Ops.Run(Engines.Ffmpeg, "-hide_banner -i " + Ops.Q(fastVideo), out probe2);
                string cnt; Ops.Run(Engines.Ffmpeg, "-hide_banner -ss 1.7 -t 2 -i " + Ops.Q(fastVideo) + " -an -vf crop=400:60:0:0,mpdecimate=hi=600:lo=300:frac=0.01 -fps_mode passthrough -f null -", out cnt);
                var fm = System.Text.RegularExpressions.Regex.Matches(cnt, @"frame=\s*(\d+)");
                int real = fm.Count > 0 ? int.Parse(fm[fm.Count - 1].Groups[1].Value) / 2 : 0;
                check("fast recording, moving, with mic", probe2.Contains(want + " tbr") && probe2.Contains(scrb.Width + "x" + scrb.Height) && real >= (ScreenRecorder.LastGrabber == "gfx" ? want * 3 / 4 : 20),
                      ScreenRecorder.LastGrabber + "  screen " + hz + " Hz  real pictures/s " + real + "/" + want + "  audio=" + probe2.Contains("Audio:"));
                check("frames for the screen", ScreenRecorder.FramesFor(320, 240) == 240 && ScreenRecorder.FramesFor(60, 59) == 60 && ScreenRecorder.FramesFor(60, 240) == 60 && ScreenRecorder.FramesFor(120, 0) == 120, "");
                check("mic offset", ScreenRecorder.MicOffset(10, 10.25) == "-itsoffset 0.250 " && ScreenRecorder.MicOffset(10.5, 10) == "-ss 0.500 " && ScreenRecorder.MicOffset(0, 10) == "-itsoffset 0.000 ", "");
                check("drag to the edge", ScreenPicker.SnapToScreen(new Rectangle(0, 0, 1919, 1079), new Rectangle(0, 0, 1920, 1080)) == new Rectangle(0, 0, 1920, 1080) &&
                      ScreenPicker.SnapToScreen(new Rectangle(100, 100, 400, 260), new Rectangle(0, 0, 1920, 1080)) == new Rectangle(100, 100, 400, 260), "");

                // 11. the recording & shortcuts window
                foreach (var lang in new[] { "ar", "en" })
                {
                    Settings.Lang = lang;
                    var ssf = new ScreenSettingsForm();
                    ssf.Show(); Application.DoEvents();
                    using (var b = new Bitmap(ssf.Width, ssf.Height)) { ssf.DrawToBitmap(b, new Rectangle(0, 0, ssf.Width, ssf.Height)); b.Save(Path.Combine(od, "screen-settings-" + lang + ".png"), ImageFormat.Png); }
                    ssf.Close();
                }
                Settings.Load();

                Console.WriteLine("PASS " + ok + "  FAIL " + bad);
                return bad == 0 ? 0 : 1;
            }
            if (args[0] == "--pptx") // --pptx <pdf>: PDF → PowerPoint
            {
                Engines.Refresh();
                try { Console.WriteLine("OK " + PdfOps.ToPptx(args[1], "pptx")[0]); return 0; }
                catch (Exception ex) { Console.WriteLine(ex.ToString()); return 1; }
            }
            if (args[0] == "--ocr") // --ocr <pdf> <txt|docx>
            {
                Engines.Refresh();
                try { Console.WriteLine("OK " + PdfOps.ToText(args[1], args[2])[0]); return 0; }
                catch (Exception ex) { Console.WriteLine(ex.ToString()); return 1; }
            }
            if (args[0] == "--editor-shots") // --editor-shots <image> <out dir> [media file] : render each tool window to a PNG
            {
                Settings.Load(); Engines.Refresh();
                Directory.CreateDirectory(args[2]);
                var forms = new List<KeyValuePair<string, Func<Form>>>
                {
                    new KeyValuePair<string, Func<Form>>("photo", () => new PhotoEditor(args[1])),
                    new KeyValuePair<string, Func<Form>>("crop", () => new CropEditor(args[1])),
                    new KeyValuePair<string, Func<Form>>("annotate", () => new MarkupEditor(args[1], false)),
                    new KeyValuePair<string, Func<Form>>("redact", () => new MarkupEditor(args[1], true)),
                    new KeyValuePair<string, Func<Form>>("bg", () => new BackgroundEditor(args[1])),
                    new KeyValuePair<string, Func<Form>>("meta", () => new MetadataWindow(args.Length > 3 ? args[3] : args[1])),
                };
                foreach (var kv in forms)
                {
                    try
                    {
                        var f = kv.Value();
                        f.StartPosition = FormStartPosition.Manual; f.Location = new Point(-4000, 0);
                        f.Show(); Application.DoEvents(); System.Threading.Thread.Sleep(300); Application.DoEvents();
                        using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(Path.Combine(args[2], kv.Key + ".png"), ImageFormat.Png); }
                        var ew = f as EditorWindow;
                        if (ew != null)
                        {
                            // exercise the save path: tweak something, then render the full-size result
                            var t = typeof(EditorWindow);
                            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
                            var tb = f.GetType().GetField("exposure", flags) ?? f.GetType().GetField("padding", flags);
                            if (tb != null) { var bar = (TrackBar)tb.GetValue(f); bar.Value = Math.Min(bar.Maximum, 60); }
                            var cropField = f.GetType().GetField("crop", flags);
                            if (cropField != null) cropField.SetValue(f, new RectangleF(60, 120, 380, 380));
                            var marks = f.GetType().GetField("marks", flags);
                            if (marks != null)
                            {
                                var list = (List<Mark>)marks.GetValue(f);
                                list.Add(new Mark { Kind = kv.Key == "redact" ? "redact" : "arrow", Color = Color.Red, Width = 12, RedactMode = 1, Points = { new PointF(40, 40), new PointF(300, 260) } });
                                list.Add(new Mark { Kind = "text", Color = Color.Yellow, Width = 10, Text = "مرحبا Hello", Points = { new PointF(40, 520) } });
                            }
                            var src = (Bitmap)t.GetField("Source", flags).GetValue(f);
                            f.GetType().GetMethod("BeforeSave", flags).Invoke(f, null);
                            using (var copy = new Bitmap(src))
                            using (var res = (Bitmap)f.GetType().GetMethod("RenderFull", flags).Invoke(f, new object[] { copy }))
                                res.Save(Path.Combine(args[2], kv.Key + "_result.png"), ImageFormat.Png);
                        }
                        f.Close();
                        Console.WriteLine("ok " + kv.Key);
                    }
                    catch (Exception ex) { Console.WriteLine("FAIL " + kv.Key + ": " + ex); }
                }
                return 0;
            }
            if (args[0] == "--media-shots") // --media-shots <video> <audio> <out dir>: open each audio/video window, screenshot, run its Apply
            {
                Settings.Load(); Engines.Refresh();
                Directory.CreateDirectory(args[3]);
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var cases = new[] { new { name = "trim_video", file = args[1], mode = MediaToolWindow.Mode.Trim }, new { name = "bleep_video", file = args[1], mode = MediaToolWindow.Mode.Bleep },
                                    new { name = "trim_audio", file = args[2], mode = MediaToolWindow.Mode.Trim }, new { name = "bleep_audio", file = args[2], mode = MediaToolWindow.Mode.Bleep },
                                    new { name = "channels_audio", file = args[2], mode = MediaToolWindow.Mode.Channels } };
                foreach (var c in cases)
                {
                    try
                    {
                        var f = new MediaToolWindow(c.file, c.mode);
                        f.StartPosition = FormStartPosition.Manual; f.Location = new Point(-4000, 0);
                        f.Show();
                        for (int i = 0; i < 40; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(100); } // let the waveform/thumbnails load
                        var tl = (Timeline)f.GetType().GetField("timeline", flags).GetValue(f);
                        tl.Start = 0.5; tl.End = 2.2;
                        if (c.mode == MediaToolWindow.Mode.Bleep) tl.Ranges.Add(new[] { 1.0, 1.6 });
                        tl.Invalidate(); Application.DoEvents();
                        using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(Path.Combine(args[3], c.name + ".png"), ImageFormat.Png); }
                        Program.TestResults.Clear();
                        f.GetType().GetMethod("Apply", flags).Invoke(f, null);
                        var r = Program.TestResults.FirstOrDefault();
                        bool ok = r != null && r.Errors.Count == 0 && r.Outputs.Count == 1 && File.Exists(r.Outputs[0]);
                        Console.WriteLine((ok ? "ok   " : "FAIL ") + c.name + " peaks=" + (tl.Peaks != null) + " thumbs=" + tl.Thumbs.Count + " -> " +
                                          (r == null ? "no result" : string.Join(" | ", r.Outputs.Select(o => Path.GetFileName(o) + " " + MediaOps.Probe(o).Duration.ToString("0.00", Ops.Inv) + "s")) + string.Join("; ", r.Errors)));
                    }
                    catch (Exception ex) { Console.WriteLine("FAIL " + c.name + ": " + ex); }
                }
                return 0;
            }
            if (args[0] == "--organizer") // --organizer <pdf> <out png>: reverse pages, rotate the first, save
            {
                Engines.Refresh();
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var f = new PdfOrganizer(args[1]);
                f.StartPosition = FormStartPosition.Manual; f.Location = new Point(-4000, 0);
                f.Show(); Application.DoEvents();
                var list = (System.Collections.IList)f.GetType().GetField("pages", flags).GetValue(f);
                var items = list.Cast<object>().Reverse().ToList();
                list.Clear(); foreach (var it in items) list.Add(it);
                var rot = items[0].GetType().GetField("Rotation");
                rot.SetValue(items[0], 90);
                ((Control)f.GetType().GetField("grid", flags).GetValue(f)).Invalidate(); Application.DoEvents();
                using (var b = new Bitmap(f.Width, f.Height)) { f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height)); b.Save(args[2], ImageFormat.Png); }
                Program.TestResults.Clear();
                f.GetType().GetMethod("Save", flags).Invoke(f, null);
                var r = Program.TestResults.FirstOrDefault();
                Console.WriteLine(r == null ? "no result" : (r.Errors.Count == 0 ? "ok " + r.Outputs[0] + " pages=" + PdfTools.PageCount(r.Outputs[0]) : "FAIL " + string.Join("; ", r.Errors)));
                return 0;
            }
            if (args[0] == "--make-big-pdf") // --make-big-pdf <out.pdf>: photo-heavy PDF with real text on the first page (via Word if present)
            {
                var pages = new List<System.Windows.Media.Imaging.BitmapSource>();
                var rnd = new Random(3);
                for (int i = 0; i < 4; i++)
                {
                    using (var b = new Bitmap(4000, 3000))
                    {
                        using (var g = Graphics.FromImage(b))
                        {
                            using (var br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 4000, 3000), Color.FromArgb(rnd.Next(256), rnd.Next(256), rnd.Next(256)), Color.FromArgb(rnd.Next(256), rnd.Next(256), rnd.Next(256)), 30f))
                                g.FillRectangle(br, 0, 0, 4000, 3000);
                            for (int k = 0; k < 4000; k++) // texture so JPEG has real work to do
                                using (var pb = new SolidBrush(Color.FromArgb(rnd.Next(60, 200), rnd.Next(256), rnd.Next(256), rnd.Next(256))))
                                    g.FillEllipse(pb, rnd.Next(4000), rnd.Next(3000), rnd.Next(8, 90), rnd.Next(8, 90));
                            g.DrawString("صفحة " + (i + 1) + " Page", new Font("Segoe UI", 160, FontStyle.Bold), Brushes.White, 200, 200);
                        }
                        using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); ms.Position = 0; pages.Add(System.Windows.Media.Imaging.BitmapFrame.Create(ms, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad)); }
                    }
                }
                Pdf.WriteImages(pages, args[1]);
                Console.WriteLine("made " + args[1] + " " + Ops.Size(new FileInfo(args[1]).Length));
                return 0;
            }
            if (args[0] == "--pdf-levels") // --pdf-levels <pdf>: compress at each level and report
            {
                Engines.Refresh();
                Console.WriteLine("original " + Ops.Size(Ops.SizeOf(args[1])) + " pages=" + PdfTools.PageCount(args[1]));
                for (int lv = 0; lv < 4; lv++)
                {
                    try
                    {
                        var t0 = DateTime.Now;
                        string o = PdfTools.CompressLevel(args[1], lv);
                        string chk; Ops.Run(Engines.Qpdf, "--check " + Ops.Q(o), out chk);
                        Console.WriteLine("level " + lv + ": " + Ops.Size(Ops.SizeOf(o)) + " pages=" + PdfTools.PageCount(o) + " check=" + (chk.Contains("No syntax or stream encoding errors") ? "ok" : "PROBLEM") +
                                          " time=" + (DateTime.Now - t0).TotalSeconds.ToString("0.0") + "s -> " + Path.GetFileName(o));
                    }
                    catch (Exception ex) { Console.WriteLine("level " + lv + " FAIL " + ex); }
                }
                try { var o2 = PdfTools.CompressToSize(args[1], Ops.SizeOf(args[1]) / 10); Console.WriteLine("to 10%: " + Ops.Size(Ops.SizeOf(o2))); } catch (Exception ex) { Console.WriteLine("to 10% FAIL " + ex.Message); }
                return 0;
            }
            if (args[0] == "--render") // --render <pdf> <out dir> [dpi]: every page to PNG
            {
                Directory.CreateDirectory(args[2]);
                foreach (var kv in PdfOps.RenderPagesToFiles(args[1], args[2], args.Length > 3 ? int.Parse(args[3]) : 60)) Console.WriteLine(kv.Key);
                return 0;
            }
            if (args[0] == "--compress-dialog-shot") // --compress-dialog-shot <out png>: same controls as Ui.Compress, rendered
            {
                Settings.Load();
                var dlg = new KDialog(S.T("compress"));
                dlg.AddText(S.F("compress_now", "report.pdf", "184.0 MB"), true);
                dlg.AddChoices(S.T("compress_how"), new[] { S.T("lv_light"), S.T("lv_balanced"), S.T("lv_strong"), S.T("lv_max"), S.T("by_percent"), S.T("custom_size") }, 1);
                dlg.AddChoices(S.T("compress_pct"), new[] { "75%", "50%", "25%", "10%" }, 1);
                dlg.AddInput(S.T("target_mb"), "92", 160);
                dlg.AddText(S.T("compress_levels_note"));
                dlg.AddText(S.T("pdf_raster_note"));
                dlg.AddButton(S.T("cancel"), false, () => { });
                dlg.AddButton(S.T("compress"), true, () => { });
                dlg.StartPosition = FormStartPosition.Manual; dlg.Location = new Point(-4000, 0);
                dlg.Show(); Application.DoEvents();
                using (var b = new Bitmap(dlg.Width, dlg.Height)) { dlg.DrawToBitmap(b, new Rectangle(0, 0, dlg.Width, dlg.Height)); b.Save(args[1], ImageFormat.Png); }
                return 0;
            }
            if (args[0] == "--split-tests") // --split-tests <pdf>
            {
                Engines.Refresh();
                string src = args[1];
                int n = PdfTools.PageCount(src);
                Console.WriteLine("pages " + n);
                Func<string, string> summary = folder => string.Join(" | ", Directory.GetFiles(folder).OrderBy(x => x).Select(x => Path.GetFileName(x) + "=" + PdfTools.PageCount(x) + "p"));
                Console.WriteLine("halves: " + summary(PdfTools.SplitRanges(src, PdfTools.EqualParts(n, 2))));
                Console.WriteLine("3 equal: " + summary(PdfTools.SplitRanges(src, PdfTools.EqualParts(n, 3))));
                Console.WriteLine("every 100: " + summary(PdfTools.SplitEvery(src, 100)));
                var custom = "1-50, ١٠١-٢٠٠، 300-365".Split(new[] { ',', '،' }).Select(r => PdfTools.NormalizeRanges(r, n)).ToList();
                Console.WriteLine("custom: " + summary(PdfTools.SplitRanges(src, custom)));
                var t0 = DateTime.Now;
                var org = new PdfOrganizer(src);
                Console.WriteLine("organizer constructed in " + (DateTime.Now - t0).TotalSeconds.ToString("0.00") + "s");
                org.StartPosition = FormStartPosition.Manual; org.Location = new Point(-4000, 0);
                org.Show();
                for (int i = 0; i < 30; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(100); }
                using (var b = new Bitmap(org.Width, org.Height)) { org.DrawToBitmap(b, new Rectangle(0, 0, org.Width, org.Height)); b.Save(Path.Combine(Path.GetDirectoryName(src), "organizer365.png"), ImageFormat.Png); }
                org.Close();
                return 0;
            }
            if (args[0] == "--terminal") // --terminal <file>: run the Terminal action
            {
                Settings.Load();
                Ui.TerminalDryRun = true;
                Ui.Terminal(new List<string> { args[1] });
                string check = Ui.LastTerminalScript + "; Write-Output ('CWD=' + (Get-Location).Path); Write-Output ('F=' + $f); Write-Output ('EXISTS=' + (Test-Path -LiteralPath $f))";
                string psOut;
                Ops.Run("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(check)), out psOut);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "klem_terminal_check.txt"), psOut, Encoding.UTF8);
                Console.WriteLine("written");
                return 0;
            }
            if (args[0] == "--probe") // --probe <word|excel|ppt> <file> <ext> : one Office call with the full stack trace
            {
                Engines.Refresh();
                try
                {
                    var r = args[1] == "excel" ? OfficeOps.Excel(args[2], args[3]) : args[1] == "ppt" ? OfficeOps.PowerPoint(args[2], args[3]) : OfficeOps.Word(args[2], args[3]);
                    Console.WriteLine("OK " + r[0]);
                    return 0;
                }
                catch (Exception ex) { Console.WriteLine(ex.ToString()); return 1; }
            }
            string dir = args[0];
            Directory.CreateDirectory(dir);
            Native.MakeDpiAware();
            Settings.Lang = "en";
            Engines.Refresh();
            Log("ffmpeg=" + Engines.Ffmpeg + " word=" + Engines.Word + " excel=" + Engines.Excel + " ppt=" + Engines.PowerPoint + " edge=" + Engines.Edge);

            var samples = MakeSamples(dir);
            foreach (var f in samples)
            {
                foreach (WheelKind kind in new[] { WheelKind.Convert, WheelKind.Tools })
                {
                    var items = Catalog.Build(kind, new List<string> { f });
                    Log("== " + Path.GetFileName(f) + " / " + kind + ": " + string.Join(", ", items.Select(i => i.Label)));
                    foreach (var it in items)
                    {
                        if (it.OnUi || it.IsMore || it.Label == S.T("read_qr")) continue; // QR is tested on a real code below
                        if (it.Need != null && !Engines.Has(it.Need)) { skip++; continue; }
                        try
                        {
                            var r = it.Run(new List<string> { f });
                            bool ok = r.Errors.Count == 0 && (r.Outputs.Count > 0 || r.ClipboardText != null || r.Message != null) && r.Outputs.All(o => File.Exists(o) || Directory.Exists(o)) &&
                                      r.Outputs.All(o => Ops.SizeOf(o) > 0);
                            if (ok) pass++; else fail++;
                            Log((ok ? "  ok   " : "  FAIL ") + it.Label + " -> " + string.Join(" | ", r.Outputs.Select(o => Path.GetFileName(o) + " (" + Ops.Size(Ops.SizeOf(o)) + ")")) +
                                (r.Errors.Count > 0 ? "  ERR: " + string.Join("; ", r.Errors) : "") + (r.Message != null ? "  MSG: " + r.Message.Replace("\n", " / ") : ""));
                        }
                        catch (Exception ex) { fail++; Log("  FAIL " + it.Label + " EXC: " + Ops.Clean(ex)); }
                    }
                }
            }

            // multi-file tools
            var imgs = samples.Where(s => Catalog.CatOf(s) == Cat.Image).ToList();
            Try("combine pdf", () => ImageOps.CombinePdf(imgs));
            Try("zip all", () => ArchiveOps.ZipAll(samples.Take(3).ToList()));
            Try("hash", () => MiscOps.Hash(samples.Take(2).ToList()));
            // phase 1 tools
            var pdfs = samples.Where(s => Catalog.Ext(s) == "pdf").ToList();
            Try("pdf merge", () => PdfTools.Merge(new List<string> { pdfs[0], pdfs[0] }));
            Try("pdf split", () => Ops.Each(pdfs.Take(1).ToList(), f => PdfTools.Split(f)));
            Try("pdf rotate", () => Ops.Each(pdfs.Take(1).ToList(), f => PdfTools.Rotate(f)));
            Try("pdf extract 2", () => Ops.Each(pdfs.Take(1).ToList(), f => PdfTools.Extract(f, PdfTools.NormalizeRanges("٢", 2))));
            Try("pdf strip info", () => Ops.Each(pdfs.Take(1).ToList(), f => PdfTools.StripInfo(f)));
            Try("pdf to 25%", () => Ops.Each(pdfs.Take(1).ToList(), f => { var o = PdfTools.CompressToSize(f, Ops.SizeOf(f) / 4); Log("     " + Ops.Size(Ops.SizeOf(f)) + " -> " + Ops.Size(Ops.SizeOf(o))); return o; }));
            Try("image to 30 KB", () => Ops.Each(imgs.Take(1).ToList(), f => { var o = ImageOps.ToSize(f, 30 * 1024); if (Ops.SizeOf(o) > 30 * 1024) throw new Exception("too big " + Ops.SizeOf(o)); return o; }));
            Try("collage", () => ImageOps.Collage(imgs.Concat(imgs).ToList()));
            string qr = Path.Combine(dir, "qr.png");
            var writer = new ZXing.BarcodeWriter { Format = ZXing.BarcodeFormat.QR_CODE, Options = new ZXing.QrCode.QrCodeEncodingOptions { Width = 300, Height = 300, Margin = 2, CharacterSet = "UTF-8" } };
            using (var qb = writer.Write("https://example.com/كلمنتينة")) qb.Save(qr, ImageFormat.Png);
            Try("read qr", () => { var r = ImageOps.ReadCodes(new List<string> { qr }); if (r.ClipboardText != "https://example.com/كلمنتينة") throw new Exception("got " + r.ClipboardText); return r; });
            CodesAndMarks(dir);
            WordCopies(dir);
            // compression levels (the Compress window's choices)
            for (int lv = 0; lv < 4; lv++)
            {
                int level = lv;
                Try("pdf level " + lv, () => Ops.Compress(pdfs.Take(1).ToList(), f => PdfTools.CompressLevel(f, level)));
                Try("image level " + lv, () => Ops.Compress(imgs.Skip(1).Take(1).ToList(), f => ImageOps.CompressLevel(f, level)));
            }

            // phase 4 conversions
            string svg = Path.Combine(dir, "logo.svg");
            File.WriteAllText(svg,
                "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 200 120' width='200' height='120'>" +
                "<defs><linearGradient id='g' x1='0' y1='0' x2='1' y2='1'><stop offset='0' stop-color='#ffb44a'/><stop offset='1' stop-color='#f0601a'/></linearGradient></defs>" +
                "<rect x='4' y='4' width='192' height='112' rx='16' fill='url(#g)'/>" +
                "<circle cx='60' cy='60' r='34' fill='#fff' fill-opacity='.85' stroke='#7a2e0a' stroke-width='4'/>" +
                "<path d='M120 30l40 30-40 30z' fill='#2e8b57'/><path d='M100 100a10 10 0 1110 10' stroke='#000' fill='none'/>" +
                "<g transform='translate(130 105) scale(.8)'><text x='0' y='0' font-size='18' fill='#fff' text-anchor='middle'>كلمنتينة</text></g></svg>");
            Try("svg -> png", () => Ops.Each(new List<string> { svg }, f => ImageOps.ConvertTo(f, "png")));
            if (Engines.Ffmpeg != null) Try("png -> avif", () => Ops.Each(imgs.Take(1).ToList(), f => ImageOps.ConvertTo(f, "avif")));
            string mdSrc = samples.First(s => s.EndsWith("notes.md"));
            Try("md -> epub", () => Ops.Each(new List<string> { mdSrc }, f => Formats.DocTo(f, "epub")));
            string epub = Path.Combine(dir, "notes.epub");
            Try("epub -> md", () => { var r = Ops.Each(new List<string> { epub }, f => Formats.EpubTo(f, "md")); string back = File.ReadAllText(r.Outputs[0]); if (!back.Contains("عنوان")) throw new Exception("round trip lost text: " + back); return r; });
            Try("epub -> txt", () => Ops.Each(new List<string> { epub }, f => Formats.EpubTo(f, "txt")));
            Try("epub -> html", () => Ops.Each(new List<string> { epub }, f => Formats.EpubTo(f, "html")));
            if (Engines.Word)
            {
                Try("epub -> docx", () => Ops.Each(new List<string> { epub }, f => Formats.EpubTo(f, "docx")));
                Try("epub -> pdf", () => Ops.Each(new List<string> { epub }, f => Formats.EpubTo(f, "pdf")));
                var docx = samples.FirstOrDefault(s => s.EndsWith("letter.docx"));
                if (docx != null)
                {
                    Try("docx -> md", () => Ops.Each(new List<string> { docx }, f => Formats.DocTo(f, "md")));
                    Try("docx -> epub", () => Ops.Each(new List<string> { docx }, f => Formats.DocTo(f, "epub")));
                }
            }
            string letterPdf = Directory.GetFiles(dir, "letter.pdf").FirstOrDefault() ?? pdfs[0];
            Try("pdf -> md", () => Ops.Each(new List<string> { letterPdf }, f => Formats.PdfTo(f, "md")));
            Try("pdf -> epub", () => Ops.Each(new List<string> { letterPdf }, f => Formats.PdfTo(f, "epub")));
            if (Engines.Excel) Try("pdf -> xlsx", () => Ops.Each(new List<string> { letterPdf }, f => Formats.PdfTo(f, "xlsx")));
            if (Engines.PowerPoint) Try("pdf -> pptx", () => Ops.Each(new List<string> { letterPdf }, f => Formats.PdfTo(f, "pptx")));

            var media = samples.Where(s => s.EndsWith("clip.mp4") || s.EndsWith("tone.wav")).ToList();
            if (media.Count > 0)
            {
                Try("crop video", () => Ops.Each(media.Take(1).ToList(), f => MediaOps.CropVideo(f, new Rectangle(10, 10, 301, 201))));
                Try("video level 2", () => Ops.Each(media.Take(1).ToList(), f => MediaOps.CompressVideoLevel(f, 2)));
                Try("audio level 2", () => Ops.Each(media.Skip(1).ToList(), f => MediaOps.CompressAudioLevel(f, 2)));
                Try("speed 2x", () => Ops.Each(media, f => MediaOps.Speed(f, 2)));
                Try("speed 0.5x", () => Ops.Each(media, f => MediaOps.Speed(f, 0.5)));
                Try("split 3", () => Ops.Each(media, f => MediaOps.Split(f, 3)));
                Try("join video", () => MediaOps.Join(new List<string> { media[0], media[0] }));
                Try("join audio", () => MediaOps.Join(new List<string> { media[1], media[1] }));
                Try("video to 40 KB", () => Ops.Each(media.Take(1).ToList(), f => MediaOps.VideoToSize(f, 40 * 1024)));
                Try("audio to 20 KB", () => Ops.Each(media.Skip(1).ToList(), f => MediaOps.AudioToSize(f, 20 * 1024)));
                Try("strip media", () => Ops.Each(media, f => MediaOps.StripMetadata(f)));
            }
            if (media.Count > 0) Try("trim 1s-2s", () => Ops.Each(media, f => MediaOps.Trim(f, MediaOps.ParseTime("0:01"), MediaOps.ParseTime("٢"))));

            // wheel snapshots
            var shots = Path.Combine(dir, "_wheels");
            Directory.CreateDirectory(shots);
            var wheel = new WheelForm();
            string png = samples.First(s => s.EndsWith("sample.png"));
            Shot(wheel, shots, "img-convert-en", "en", WheelKind.Convert, new List<string> { png }, 0);
            Shot(wheel, shots, "img-tools-ar", "ar", WheelKind.Tools, new List<string> { png }, 2);
            Shot(wheel, shots, "img-actions-ar", "ar", WheelKind.Actions, new List<string> { png }, -1);
            Shot(wheel, shots, "video-convert-ar", "ar", WheelKind.Convert, new List<string> { Path.Combine(dir, "clip.mp4") }, 1);
            Shot(wheel, shots, "multi-tools-en", "en", WheelKind.Tools, imgs, -2);
            Shot(wheel, shots, "pdf-convert-ar", "ar", WheelKind.Convert, new List<string> { samples.First(s => s.EndsWith(".pdf")) }, 3);
            Shot(wheel, shots, "empty", "ar", WheelKind.Convert, new List<string>(), -1);
            GlyphSheet(Path.Combine(shots, "glyphs.png"));

            Log(string.Format("\nPASS {0}  FAIL {1}  SKIP {2}", pass, fail, skip));
            File.WriteAllText(Path.Combine(dir, "_log.txt"), log.ToString(), Encoding.UTF8);
            Console.WriteLine(log.ToString());
            return fail == 0 ? 0 : 1;
        }

        static void Try(string name, Func<OpResult> f)
        {
            try
            {
                var r = f();
                bool ok = r.Errors.Count == 0;
                if (ok) pass++; else fail++;
                Log((ok ? "  ok   " : "  FAIL ") + name + " -> " + string.Join(" | ", r.Outputs.Select(Path.GetFileName)) + (r.Message != null ? "  MSG: " + r.Message.Replace("\n", " / ") : "") +
                    (r.Errors.Count > 0 ? " ERR " + string.Join("; ", r.Errors) : ""));
            }
            catch (Exception ex) { fail++; Log("  FAIL " + name + " EXC: " + Ops.Clean(ex)); }
        }

        static void Shot(WheelForm w, string dir, string name, string lang, WheelKind kind, List<string> files, int hover)
        {
            Settings.Lang = lang;
            w.Present(kind, files, new Point(400, 400), false);
            w.HoverForTest(hover);
            using (var bmp = w.Snapshot())
            using (var bg = new Bitmap(bmp.Width, bmp.Height))
            {
                using (var g = Graphics.FromImage(bg))
                {
                    using (var br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, bg.Width, bg.Height), Color.FromArgb(240, 140, 80), Color.FromArgb(150, 130, 200), 45f))
                        g.FillRectangle(br, 0, 0, bg.Width, bg.Height);
                    g.DrawImage(bmp, 0, 0);
                }
                bg.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
            }
            w.Dismiss();
        }

        static void GlyphSheet(string path)
        {
            var fields = typeof(Glyphs).GetFields();
            using (var bmp = new Bitmap(900, 40 * ((fields.Length + 5) / 6)))
            using (var g = Graphics.FromImage(bmp))
            using (var gf = new Font("Segoe Fluent Icons", 20, GraphicsUnit.Pixel))
            using (var tf = new Font("Segoe UI", 11, GraphicsUnit.Pixel))
            {
                g.Clear(Color.White);
                for (int i = 0; i < fields.Length; i++)
                {
                    int x = (i % 6) * 150, y = (i / 6) * 40;
                    g.DrawString((string)fields[i].GetValue(null), gf, Brushes.Black, x + 4, y + 6);
                    g.DrawString(fields[i].Name, tf, Brushes.DimGray, x + 34, y + 12);
                }
                bmp.Save(path, ImageFormat.Png);
            }
        }

        static void Log(string s) { log.AppendLine(s); }

        static List<string> MakeSamples(string dir)
        {
            var list = new List<string>();
            // transparent PNG
            string png = Path.Combine(dir, "sample.png");
            using (var b = new Bitmap(640, 400, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(b))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.FillEllipse(Brushes.Orange, 60, 40, 320, 320);
                    g.FillRectangle(Brushes.SeaGreen, 380, 120, 200, 160);
                    g.DrawString("كلمنتينة Test", new Font("Segoe UI", 28), Brushes.Black, 120, 170);
                }
                b.Save(png, ImageFormat.Png);
            }
            list.Add(png);
            string jpg = Path.Combine(dir, "photo.jpg");
            using (var b = new Bitmap(1200, 800))
            {
                using (var g = Graphics.FromImage(b))
                using (var br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 1200, 800), Color.SkyBlue, Color.DarkOrange, 30f))
                    g.FillRectangle(br, 0, 0, 1200, 800);
                b.Save(jpg, ImageFormat.Jpeg);
            }
            list.Add(jpg);

            // the PDF made from the PNG, using our own writer
            string pdf = Path.Combine(dir, "doc.pdf");
            Pdf.WriteImages(new List<System.Windows.Media.Imaging.BitmapSource> { ImageOps.Load(png), ImageOps.Load(jpg) }, pdf);
            list.Add(pdf);

            string md = Path.Combine(dir, "notes.md");
            File.WriteAllText(md, "# عنوان Title\n\nفقرة **عريضة** و *مائلة* مع `code` و [رابط](https://example.com).\n\n- one\n- two\n\n1. first\n2. second\n\n> quote\n\n```\nx = 1\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n", new UTF8Encoding(false));
            list.Add(md);

            string csv = Path.Combine(dir, "data.csv");
            File.WriteAllText(csv, "name,city,note\nأحمد,عمّان,\"hello, world\"\nSara,Dubai,\"say \"\"hi\"\"\"\n", new UTF8Encoding(false));
            list.Add(csv);

            string srt = Path.Combine(dir, "subs.srt");
            File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,500\nمرحبا\n\n2\n00:00:04,000 --> 00:00:06,000\nSecond line\nwith two lines\n", new UTF8Encoding(false));
            list.Add(srt);

            string folder = Path.Combine(dir, "folder");
            Directory.CreateDirectory(Path.Combine(folder, "sub"));
            File.WriteAllText(Path.Combine(folder, "a.txt"), "hello");
            File.WriteAllText(Path.Combine(folder, "sub", "b.txt"), "world");
            list.Add(folder);

            string zip = Path.Combine(dir, "pack.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(folder, zip);
            list.Add(zip);

            if (Engines.Word)
            {
                string docx = Path.Combine(dir, "letter.docx");
                dynamic w = Activator.CreateInstance(Type.GetTypeFromProgID("Word.Application"));
                dynamic d = w.Documents.Add();
                d.Content.Text = "رسالة تجريبية — Test letter";
                d.SaveAs2(docx, 16); d.Close(0); w.Quit(0);
                list.Add(docx);
            }
            if (Engines.Excel)
            {
                string xlsx = Path.Combine(dir, "sheet.xlsx");
                dynamic x = Activator.CreateInstance(Type.GetTypeFromProgID("Excel.Application"));
                x.DisplayAlerts = false;
                dynamic wb = x.Workbooks.Add();
                wb.Worksheets[1].Range["A1"].Value = "الاسم"; wb.Worksheets[1].Range["B1"].Value = 42;
                wb.SaveAs(xlsx, 51); wb.Close(false); x.Quit();
                list.Add(xlsx);
            }
            if (Engines.PowerPoint)
            {
                string pptx = Path.Combine(dir, "deck.pptx");
                dynamic p = Activator.CreateInstance(Type.GetTypeFromProgID("PowerPoint.Application"));
                dynamic pres = p.Presentations.Add(0);
                dynamic s1 = pres.Slides.Add(1, 1);
                s1.Shapes[1].TextFrame.TextRange.Text = "كلمنتينة";
                pres.Slides.Add(2, 1);
                pres.SaveAs(pptx, 24); pres.Close();
                if (p.Presentations.Count == 0) p.Quit();
                list.Add(pptx);
            }
            // let go of every Office object made above and make sure those hidden instances are gone,
            // otherwise the conversions below may attach to a half-closed one
            GC.Collect();
            foreach (var name in new[] { "WINWORD", "EXCEL", "POWERPNT" })
                foreach (var pr in System.Diagnostics.Process.GetProcessesByName(name))
                    try { if (pr.StartTime > started && string.IsNullOrEmpty(pr.MainWindowTitle) && !pr.WaitForExit(8000)) pr.Kill(); } catch { }
            if (Engines.Ffmpeg != null)
            {
                string clip = Path.Combine(dir, "clip.mp4"), tone = Path.Combine(dir, "tone.wav");
                Ops.Ffmpeg("-f lavfi -i testsrc=duration=3:size=640x360:rate=25 -f lavfi -i sine=frequency=440:duration=3 -c:v libx264 -pix_fmt yuv420p -c:a aac -shortest " + Ops.Q(clip), clip);
                Ops.Ffmpeg("-f lavfi -i sine=frequency=660:duration=3 " + Ops.Q(tone), tone);
                list.Add(clip); list.Add(tone);
            }
            else File.WriteAllBytes(Path.Combine(dir, "clip.mp4"), new byte[16]); // placeholder only for the wheel snapshot
            return list;
        }
    }
}
