using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Klementina
{
    /// Screen tools that need no file: a screenshot, copying the text in part of the screen, and recording the screen.
    static class ScreenTools
    {
        /// Where screenshots or recordings go: the folder chosen in Settings, else Pictures\Klementina or
        /// Videos\Klementina (also when the chosen one can't be used, e.g. a drive that's gone).
        static string Folder(Environment.SpecialFolder root)
        {
            string chosen = root == Environment.SpecialFolder.MyPictures ? Settings.ShotDir : Settings.VideoDir;
            if (!string.IsNullOrEmpty(chosen))
            {
                try { Directory.CreateDirectory(chosen); return chosen; } catch { }
            }
            string d = DefaultFolder(root);
            Directory.CreateDirectory(d);
            return d;
        }

        public static string DefaultFolder(Environment.SpecialFolder root) { return Path.Combine(Environment.GetFolderPath(root), "Klementina"); }

        static string Stamp() { return DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss"); }

        /// Lets the user pick part of the screen; null when cancelled. The screen is frozen first, so menus and
        /// tooltips stay on the picture.
        static ScreenPicker.Result Pick(bool forRecording)
        {
            Thread.Sleep(150);              // let the wheel or menu that started this disappear from the screen
            Application.DoEvents();
            using (var picker = new ScreenPicker(forRecording))
            {
                picker.ShowDialog();
                return picker.Picked;
            }
        }

        // ---------------- screenshot ----------------

        public static OpResult Screenshot(List<string> unused)
        {
            var pick = Pick(false);
            if (pick == null) return new OpResult { Quiet = true };
            string dest = Path.Combine(Folder(Environment.SpecialFolder.MyPictures), S.T("screenshot") + " " + Stamp() + ".png");
            using (var shot = pick.Frozen.Clone(pick.ImageRect, PixelFormat.Format32bppArgb))
            {
                shot.Save(dest, ImageFormat.Png);
                try { Clipboard.SetImage(shot); } catch { }
            }
            pick.Frozen.Dispose();
            string file = dest;
            return new OpResult
            {
                Outputs = { dest },
                Message = S.T("shot_saved"),
                Click = () => { try { new MarkupEditor(file, false).Show(); } catch { Ui.RevealPath(file); } },
            };
        }

        // ---------------- text from the screen ----------------

        public static OpResult CopyText(List<string> unused)
        {
            var pick = Pick(false);
            if (pick == null) return new OpResult { Quiet = true };
            string tmp = Ops.TempDir();
            string png = Path.Combine(tmp, "area.png");
            using (var area = pick.Frozen.Clone(pick.ImageRect, PixelFormat.Format32bppArgb))
            {
                // screen text is small for the reader: twice the size reads far better (Arabic dots especially)
                int k = Math.Max(area.Width, area.Height) < 2500 ? 2 : 1;
                using (var big = new Bitmap(area.Width * k, area.Height * k))
                {
                    using (var g = Graphics.FromImage(big))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(area, 0, 0, big.Width, big.Height);
                    }
                    big.Save(png, ImageFormat.Png);
                }
            }
            pick.Frozen.Dispose();
            Program.RunWorker(() =>
            {
                try
                {
                    string text = PdfOps.OcrText(png);
                    if (string.IsNullOrWhiteSpace(text)) return new OpResult { Errors = { S.T("no_text_found") } };
                    string preview = text.Replace("\r", "").Replace('\n', ' ');
                    if (preview.Length > 90) preview = preview.Substring(0, 90) + "…";
                    return new OpResult { ClipboardText = text, Message = S.T("text_copied") + "\n" + preview };
                }
                finally { Ops.TryDelete(tmp); }
            }, false);
            return new OpResult { Quiet = true };
        }

        // ---------------- recording ----------------

        public static ScreenRecorder Recorder;

        public static bool Recording { get { return Recorder != null; } }

        /// Starts a recording of a picked area, or stops the one running.
        public static OpResult ToggleRecording(List<string> unused)
        {
            if (Recorder != null) { Recorder.Stop(); return new OpResult { Quiet = true }; }
            if (Engines.Ffmpeg == null) throw new Exception(S.T("need_ffmpeg"));
            var pick = Pick(true);
            if (pick == null) return new OpResult { Quiet = true };
            pick.Frozen.Dispose();
            Record(pick.ScreenRect, NewVideo());
            return new OpResult { Quiet = true };
        }

        /// The one-key recording: the whole screen under the pointer, at once and with nothing to pick. While a
        /// recording runs the same key pauses it, and goes on with it.
        public static OpResult RecordOrPause(List<string> unused)
        {
            if (Recorder != null) { Recorder.TogglePause(); return new OpResult { Quiet = true }; }
            if (Engines.Ffmpeg == null) throw new Exception(S.T("need_ffmpeg"));
            var r = Screen.FromPoint(Cursor.Position).Bounds;
            r.Width &= ~1; r.Height &= ~1;
            Record(r, NewVideo());
            return new OpResult { Quiet = true };
        }

        /// Ends the recording and opens the folder with the new video selected.
        public static OpResult StopAndOpen(List<string> unused)
        {
            if (Recorder != null) Recorder.Stop(true);
            return new OpResult { Quiet = true };
        }

        static string NewVideo() { return Path.Combine(Folder(Environment.SpecialFolder.MyVideos), S.T("screen_record") + " " + Stamp() + ".mp4"); }

        static void Record(Rectangle area, string dest)
        {
            Recorder = new ScreenRecorder(area, dest);
            Recorder.Finished += () => Recorder = null;
            Recorder.Start();
        }
    }

    /// Full-screen overlay over a frozen picture of the screen: drag for an area, click for a window, Space or Enter
    /// for the whole screen under the pointer, Esc to cancel.
    class ScreenPicker : Form
    {
        public class Result
        {
            public Bitmap Frozen;          // the whole virtual screen at the moment the picker opened
            public Rectangle ImageRect;    // the pick inside Frozen
            public Rectangle ScreenRect;   // the pick in screen coordinates
        }

        public Result Picked;
        readonly Bitmap frozen;
        readonly Rectangle virt;
        readonly List<Rectangle> windows;   // top-level windows, front to back, in screen coordinates
        readonly bool forRecording;
        Point down; bool dragging, pressed;
        Rectangle sel, hoverWin;
        static readonly Font HintFont = new Font("Segoe UI Semibold", 11f), SizeFont = new Font("Segoe UI", 9f);

        public ScreenPicker(bool forRecording)
        {
            this.forRecording = forRecording;
            virt = SystemInformation.VirtualScreen;
            frozen = new Bitmap(virt.Width, virt.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(frozen)) g.CopyFromScreen(virt.X, virt.Y, 0, 0, virt.Size, CopyPixelOperation.SourceCopy);
            windows = ScreenWindows.TopLevel();

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = virt;
            TopMost = true;
            ShowInTaskbar = false;
            KeyPreview = true;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
            Shown += (s, e) => { Bounds = virt; Ui.ForceForeground(Handle); Activate(); };
        }

        Point ToScreen(Point client) { return new Point(client.X + virt.X, client.Y + virt.Y); }
        Rectangle ToClient(Rectangle screen) { return new Rectangle(screen.X - virt.X, screen.Y - virt.Y, screen.Width, screen.Height); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Close(); return; }
            if (e.Button != MouseButtons.Left) return;
            pressed = true; dragging = false; down = e.Location;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (pressed && !dragging && (Math.Abs(e.X - down.X) > 4 || Math.Abs(e.Y - down.Y) > 4)) dragging = true;
            if (dragging)
                sel = Rectangle.FromLTRB(Math.Min(down.X, e.X), Math.Min(down.Y, e.Y), Math.Max(down.X, e.X), Math.Max(down.Y, e.Y));
            else
            {
                var p = ToScreen(e.Location);
                var w = windows.FirstOrDefault(r => r.Contains(p));
                hoverWin = w.IsEmpty ? Rectangle.Empty : ToClient(w);
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !pressed) return;
            pressed = false;
            if (dragging) { if (sel.Width >= 8 && sel.Height >= 8) Finish(sel); else { dragging = false; Invalidate(); } }
            else if (!hoverWin.IsEmpty) Finish(hoverWin);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            else if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
                Finish(ToClient(Screen.FromPoint(Cursor.Position).Bounds));
        }

        /// The pointer stops one pixel before the screen's end, so a drag over the whole screen came out as 1919x1079:
        /// edges within 3 pixels of the screen's edge are on it.
        internal static Rectangle SnapToScreen(Rectangle r, Rectangle scr)
        {
            int l = Math.Abs(r.Left - scr.Left) <= 3 ? scr.Left : r.Left, t = Math.Abs(r.Top - scr.Top) <= 3 ? scr.Top : r.Top;
            int rr = Math.Abs(r.Right - scr.Right) <= 3 ? scr.Right : r.Right, b = Math.Abs(r.Bottom - scr.Bottom) <= 3 ? scr.Bottom : r.Bottom;
            return Rectangle.FromLTRB(l, t, rr, b);
        }

        void Finish(Rectangle client)
        {
            var r = Rectangle.Intersect(client, new Rectangle(0, 0, virt.Width, virt.Height));
            r = SnapToScreen(r, ToClient(Screen.FromRectangle(new Rectangle(r.X + virt.X, r.Y + virt.Y, r.Width, r.Height)).Bounds));
            if (forRecording) { r.Width &= ~1; r.Height &= ~1; }    // video encoders need even sizes
            if (r.Width < 8 || r.Height < 8) return;
            Picked = new Result { Frozen = frozen, ImageRect = r, ScreenRect = new Rectangle(r.X + virt.X, r.Y + virt.Y, r.Width, r.Height) };
            Close();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.DrawImageUnscaled(frozen, 0, 0);
            var focus = dragging ? sel : hoverWin;
            using (var dim = new Region(new Rectangle(0, 0, Width, Height)))
            {
                if (!focus.IsEmpty) dim.Exclude(focus);
                using (var b = new SolidBrush(Color.FromArgb(120, 0, 0, 0))) g.FillRegion(b, dim);
            }
            if (!focus.IsEmpty)
            {
                using (var p = new Pen(Theme.Accent, 2)) g.DrawRectangle(p, focus.X, focus.Y, focus.Width - 1, focus.Height - 1);
                string size = focus.Width + " × " + focus.Height;
                var sz = TextRenderer.MeasureText(size, SizeFont);
                int ly = focus.Bottom + 4 + sz.Height + 4 <= Height ? focus.Bottom + 4 : focus.Y - sz.Height - 8;
                var lr = new Rectangle(focus.X, Math.Max(0, ly), sz.Width + 10, sz.Height + 4);
                using (var b = new SolidBrush(Color.FromArgb(220, 30, 22, 16))) g.FillRectangle(b, lr);
                TextRenderer.DrawText(g, size, SizeFont, lr, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            // the hint, on the screen under the pointer
            string hint = S.T(forRecording ? "pick_hint_record" : "pick_hint");
            var scr = ToClient(Screen.FromPoint(Cursor.Position).Bounds);
            var hs = TextRenderer.MeasureText(hint, HintFont);
            var hr = new Rectangle(scr.X + (scr.Width - hs.Width - 32) / 2, scr.Y + 24, hs.Width + 32, hs.Height + 18);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Theme.Round(hr, hr.Height / 2f))
            using (var b = new SolidBrush(Color.FromArgb(235, 30, 22, 16))) g.FillPath(b, path);
            TextRenderer.DrawText(g, hint, HintFont, hr, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                (S.Rtl ? TextFormatFlags.RightToLeft : 0));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Picked == null) frozen.Dispose();   // a picked screen goes to the caller
            base.Dispose(disposing);
        }
    }

    /// Visible top-level windows in front-to-back order, with their real frame (without the invisible resize border).
    static class ScreenWindows
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc fn, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        public static List<Rectangle> TopLevel()
        {
            var list = new List<Rectangle>();
            uint me = (uint)Process.GetCurrentProcess().Id;
            EnumWindows((h, l) =>
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (pid == me) return true;
                if ((GetWindowLong(h, -20) & 0x80) != 0) return true;           // tool windows (tray popups and the like)
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;   // hidden store apps
                RECT r;
                if (DwmGetWindowAttribute(h, 9, out r, Marshal.SizeOf(typeof(RECT))) != 0) return true;
                var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                if (rect.Width > 20 && rect.Height > 20) list.Add(rect);
                return true;
            }, IntPtr.Zero);
            return list;
        }
    }

    /// One screen recording: FFmpeg grabs the area (with the pointer) and the microphone, a small bar shows the time
    /// with Pause and Stop buttons, and an outline marks the area. Both stand outside the area, so neither is in the
    /// video. When the area fills the screen there is no such place: the bar is then hidden from recordings, or, next
    /// to NVIDIA's recorder (it stops as soon as a hidden window opens), left out: a short notice first, a red dot on
    /// the tray icon, and the bar only while the recording is paused.
    /// A pause ends the running part, and going on starts a new one: nothing shown in between is ever written to disk.
    /// The parts are joined at the end.
    class ScreenRecorder
    {
        /// What is recorded between two pauses, by an FFmpeg for the pictures and one for the sound.
        class Part
        {
            public Process Video, Sound;
            public string VideoFile, SoundFile;
            // seconds on the Stopwatch clock: when it was started, when the first picture and the first sound were taken,
            // and when the user paused or ended it (0: not yet)
            public double Launched, VideoStart, SoundStart, Ended;
            public double Seconds { get { return (Ended > 0 ? Ended : Clock()) - (VideoStart > 0 ? VideoStart : Launched); } }
            public readonly ManualResetEvent Closed = new ManualResetEvent(false);
        }

        public event Action Finished;
        readonly Rectangle area;
        readonly string dest, tmpDir;
        readonly List<Part> parts = new List<Part>();
        Part part;                     // the one being recorded; null during the notice and a pause
        readonly ManualResetEvent prepared = new ManualResetEvent(false);
        string mic, encoder, mouse, grabber;
        List<string> grabbers;
        int fps;
        Size size;
        RecordBar bar;
        bool pauseBar;                 // the bar is there only for the pause
        RecordOutline outline;
        RecordNotice notice;
        CursorHalo halo;
        ScreenNudge nudge;
        readonly StringBuilder log = new StringBuilder();
        bool stopping;
        internal static Action<string> Reveal = Ui.RevealPath;   // self-test: no folder window

        public ScreenRecorder(Rectangle area, string dest)
        {
            this.area = area;
            this.dest = dest;
            tmpDir = Ops.TempDir();
        }

        public bool Paused { get { return outline != null && part == null && !stopping; } }

        /// The length of the video so far, without the pauses.
        public TimeSpan Length { get { return TimeSpan.FromSeconds(parts.Sum(p => Math.Max(0, p.Seconds))); } }

        public void Start()
        {
            // the slow questions (which microphone, encoder, grabber) are answered while the notice is on the screen
            var preparing = new Thread(Prepare) { IsBackground = true };
            preparing.SetApartmentState(ApartmentState.STA);
            preparing.Start();
            Point at;
            if (RecordBar.Place(area, out at) || !NvidiaRecorder.Present) { Begin(); return; }
            // the notice is gone before the first picture is taken
            notice = new RecordNotice(area);
            notice.FormClosed += (s, e) => { notice = null; if (!stopping) Begin(); };
            notice.Show();
        }

        /// Everything the parts share. They are joined without encoding again, so a setting changed during a pause
        /// must not reach the next one.
        void Prepare()
        {
            try
            {
                mic = Settings.RecordMic ? Microphone.DshowName(Settings.RecordMicName) : null;
                fps = FramesFor(Settings.RecordFps, RefreshRate(area));
                mouse = Settings.RecordCursor ? "1" : "0";
                size = OutputSize(area.Size, Settings.RecordHeight);
                encoder = Encoder.Args(Settings.RecordQuality);
                grabbers = Grabbers(area);
            }
            catch (Exception ex) { lock (log) log.AppendLine(ex.Message); }
            finally { prepared.Set(); }
        }

        void Begin()
        {
            // not Join: a thread that used COM ends only after .NET's clean-up has run, and a picture codec can hold that up for good
            prepared.WaitOne();
            bool ok = false;
            nudge = new ScreenNudge(area);
            var first = NewPart();
            if (grabbers != null)
            {
                StartSound(first);
                foreach (var g in grabbers)
                    if (StartVideo(g, first)) { grabber = g; ok = true; break; }
            }
            if (!ok) { StopProcess(first.Sound); Fail(); return; }
            if (Settings.RecordMic && (first.Sound == null || first.Sound.HasExited)) Say(S.T("screen_record"), S.T("no_mic"), false);
            part = first;
            outline = new RecordOutline(area);
            outline.Show();
            Point at;
            bool outside = RecordBar.Place(area, out at);
            if (outside || !NvidiaRecorder.Present) ShowBar(at, !outside);
            // the yellow circle and click rings are real windows, so the recording sees them
            if (Settings.RecordHalo || Settings.RecordClicks)
            {
                halo = new CursorHalo(Settings.RecordHalo, Settings.RecordClicks);
                halo.Show();
            }
        }

        void ShowBar(Point at, bool hide)
        {
            bar = new RecordBar(at, hide, () => Length, () => Paused, PauseClicked, () => Stop());
            bar.Show();
        }

        void PauseClicked()
        {
            TogglePause();
            if (Program.App != null) Program.App.RecordingChanged();
        }

        Part NewPart()
        {
            int n = parts.Count;
            var p = new Part { VideoFile = Path.Combine(tmpDir, "rec" + n + ".mkv"), SoundFile = Path.Combine(tmpDir, "mic" + n + ".mkv") };
            parts.Add(p);
            return p;
        }

        /// Pauses the recording, or goes on with it. Nothing happens before it has begun.
        public void TogglePause()
        {
            if (stopping || outline == null) return;
            if (part != null) Pause(); else Resume();
        }

        void Pause()
        {
            var p = part;
            part = null;
            End(p);
            var th = new Thread(() =>
            {
                Close(p);
                // only now, or the last pictures would show the bar
                var o = outline;
                if (o != null) try { o.BeginInvoke(new Action(ShowPauseBar)); } catch (InvalidOperationException) { }
            });
            th.IsBackground = true;
            th.Start();
        }

        void ShowPauseBar()
        {
            if (!Paused || bar != null) return;
            Point at;
            RecordBar.Place(area, out at);
            pauseBar = true;
            ShowBar(at, false);
        }

        void Resume()
        {
            foreach (var before in parts) before.Closed.WaitOne(5000);     // the microphone is free again
            RecordBar gone = pauseBar ? bar : null;
            if (gone != null)
            {
                bar = null;
                pauseBar = false;
                gone.Opacity = 0;          // out of sight at once: Windows fades a closing window out
                Thread.Sleep(80);
            }
            var next = NewPart();
            StartSound(next);
            // the same grabber as before: another one's pictures could not be joined to the first
            bool ok = StartVideo(grabber, next) || StartVideo(grabber, next);
            if (gone != null) gone.Close();
            if (ok) { part = next; return; }
            StopProcess(next.Sound);
            next.Sound = null;
            parts.Remove(next);
            Stop();                        // what there is so far is kept
        }

        static string filters;
        internal static string LastGrabber = "";     // which grabber the last recording used (for the self-test)

        /// The ways to grab this area, best first:
        ///   gfx       Windows Graphics Capture with the picture staying on the graphics card up to its encoder: every
        ///             picture a 240 Hz screen shows. Windows 11 (Windows 10 draws a yellow frame around the screen).
        ///   ddagrab   Desktop Duplication, about 170 a second; the main screen only, when it's the only one
        ///   gdigrab   the classic one, about 50 at full screen; any area, also across screens
        static List<string> Grabbers(Rectangle area)
        {
            var list = new List<string>();
            if (filters == null)
            {
                try { Ops.Run(Engines.Ffmpeg, "-hide_banner -filters", out filters); } catch { filters = ""; }
            }
            if (filters.Contains("gfxcapture") && WindowsBuild() >= 22000 && Screen.FromRectangle(area).Bounds.Contains(area)) list.Add("gfx");
            if (filters.Contains("ddagrab") && Screen.AllScreens.Length == 1 && Screen.PrimaryScreen.Bounds.Contains(area)) list.Add("ddagrab");
            list.Add("gdigrab");
            return list;
        }

        static int WindowsBuild()
        {
            int build = 0;
            try { int.TryParse(Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "0") as string, out build); } catch { }
            return build;
        }

        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Point p, uint flags);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateDC(string driver, string device, string output, IntPtr mode);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr dc, int index);

        /// The chosen frames per second, but no more than the screen shows: the extra ones could only be repeats, and
        /// repeating unevenly (240 pictures into 320 frames) makes movement jerky.
        internal static int FramesFor(int chosen, int refresh) { return refresh >= 24 && chosen > refresh + 1 ? refresh : chosen; }

        internal static int RefreshRate(Rectangle area)
        {
            IntPtr dc = CreateDC(null, Screen.FromRectangle(area).DeviceName, null, IntPtr.Zero);
            if (dc == IntPtr.Zero) return 0;
            try { return GetDeviceCaps(dc, 116); } finally { DeleteDC(dc); }   // VREFRESH
        }

        /// The video's size: the area itself, made smaller to the chosen height, and never larger than 4K.
        internal static Size OutputSize(Size area, int height)
        {
            double k = 1;
            if (height > 0 && area.Height > height) k = (double)height / area.Height;
            k = Math.Min(k, Math.Min(3840.0 / area.Width, 2160.0 / area.Height));
            if (k >= 1) return area;
            return new Size(Math.Max(2, (int)(area.Width * k) & ~1), Math.Max(2, (int)(area.Height * k) & ~1));
        }

        /// Makes FFmpeg write the clock time of the first picture to its log, without touching the pictures.
        const string FirstPicture = "setpts='PTS+0*if(eq(N,0),print(RTCTIME,16),0)'";

        /// Starts FFmpeg; false when it quits within the first second (a grabber or encoder it couldn't open).
        bool StartVideo(string grabber, Part to)
        {
            to.VideoStart = 0;
            lock (log) log.Clear();
            string scale = size == area.Size ? "" : ",scale=" + size.Width + ":" + size.Height + ":flags=lanczos";
            string args = "-hide_banner -loglevel error -y -thread_queue_size 1024 ";
            string pixels = " -pix_fmt yuv420p";
            LastGrabber = grabber;
            var b = Screen.FromRectangle(area).Bounds;
            if (grabber == "gfx")
            {
                // max_framerate well above the screen's: at the exact rate it skips a picture that comes a little early
                string src = "gfxcapture=hmonitor=" + MonitorFromPoint(new Point(area.X + area.Width / 2, area.Y + area.Height / 2), 2).ToInt64() +
                             ":max_framerate=1000:capture_cursor=" + mouse +
                             ":crop_left=" + (area.X - b.X) + ":crop_top=" + (area.Y - b.Y) + ":crop_right=" + (b.Right - area.Right) + ":crop_bottom=" + (b.Bottom - area.Bottom);
                if (scale.Length > 0) src += ":width=" + size.Width + ":height=" + size.Height + ":resize_mode=scale:scale_mode=bicubic";
                if (encoder.StartsWith("h264_nvenc", StringComparison.Ordinal))
                {
                    // the card turns the colours into video ones by the BT.601 rule: say so in the file, or players guess
                    src += ",setparams=colorspace=smpte170m:range=tv:color_primaries=bt709:color_trc=bt709";
                    pixels = "";
                }
                else src += ",hwdownload,format=bgra";
                args += "-f lavfi -i " + Ops.Q(src + "," + FirstPicture) + " ";
            }
            else if (grabber == "ddagrab")
                args += "-f lavfi -i " + Ops.Q("ddagrab=framerate=" + fps + ":draw_mouse=" + mouse +
                        ":offset_x=" + (area.X - b.X) + ":offset_y=" + (area.Y - b.Y) + ":video_size=" + area.Width + "x" + area.Height +
                        ",hwdownload,format=bgra" + scale + "," + FirstPicture) + " ";
            else
                args += "-f gdigrab -framerate " + fps + " -draw_mouse " + mouse + " " +
                        "-offset_x " + area.X + " -offset_y " + area.Y + " -video_size " + area.Width + "x" + area.Height + " -i desktop " +
                        "-vf " + Ops.Q(FirstPicture + scale) + " ";
            // a steady frame rate: the grabbers deliver a picture when the screen changes, the video repeats the last one between
            args += "-c:v " + encoder + pixels + " -fps_mode cfr -r " + fps + " " + Ops.Q(to.VideoFile);
            var p = Launch(args, line =>
            {
                double us;
                if (to.VideoStart > 0 || !Printed(line, out us)) return false;
                to.VideoStart = Clock() - ((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds - us / 1e6);
                return true;
            });
            to.Launched = Clock();
            for (int i = 0; i < 12; i++)
            {
                if (p.WaitForExit(100)) { p.Dispose(); return false; }
                if (to.VideoStart == 0) nudge.Flip();
            }
            if (grabber == "gfx") nudge.Beat(); else nudge.Hide();
            to.Video = p;
            // it quit on its own (not at a pause or the end): save what there is
            Action lost = () => { if (part == to) Stop(); };
            p.Exited += (s, e) => { var o = outline; if (part == to && o != null) try { o.BeginInvoke(lost); } catch (InvalidOperationException) { } };
            return true;
        }

        /// Records the microphone to a file of its own; its first sound's time comes on the same clock as Stopwatch.
        /// It has an FFmpeg of its own: in one process FFmpeg holds the pictures back until the sound catches up, and
        /// Windows hands the sound over in half-second pieces, so the video froze twice a second.
        void StartSound(Part to)
        {
            if (mic == null) return;
            to.Sound = Launch("-hide_banner -loglevel error -y -thread_queue_size 1024 -f dshow -audio_buffer_size 100 -i audio=" + Ops.Q(mic) +
                " -copyts -af " + Ops.Q("asetpts='PTS+0*if(eq(N,0),print(T,16),0)'") + " -ar 48000 -ac 2 -c:a aac -b:a 160k " + Ops.Q(to.SoundFile), line =>
            {
                double t;
                if (to.SoundStart > 0 || !Printed(line, out t)) return false;
                double now = Clock();
                to.SoundStart = Math.Abs(now - t) < 3 ? t : now - 0.1;    // a driver with a clock of its own: when it arrived
                return true;
            });
        }

        static double Clock() { return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency; }

        /// The number in a line FFmpeg's print() wrote: "[Eval @ 0000...] 1798059938653063.000000".
        static bool Printed(string line, out double value)
        {
            value = 0;
            int i = line.IndexOf(']');
            return line.StartsWith("[Eval", StringComparison.Ordinal) && i > 0 &&
                   double.TryParse(line.Substring(i + 1).Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        /// Starts an FFmpeg that records until "q"; every log line goes to take first, the ones it leaves go to the log.
        Process Launch(string args, Func<string, bool> take)
        {
            var p = new Process
            {
                StartInfo = new ProcessStartInfo(Engines.Ffmpeg, args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8,
                },
                EnableRaisingEvents = true,
            };
            p.ErrorDataReceived += (s, e) => { if (e.Data != null && !take(e.Data)) lock (log) log.AppendLine(e.Data); };
            p.Start();
            try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }   // keep up while a game uses the processor
            p.BeginErrorReadLine();
            return p;
        }

        static void AskToStop(Process p) { if (p != null) try { p.StandardInput.Write("q"); p.StandardInput.Flush(); } catch { } }

        static void StopProcess(Process p)
        {
            if (p == null) return;
            AskToStop(p);
            try { if (!p.WaitForExit(15000)) { p.Kill(); p.WaitForExit(3000); } } catch { }
            p.Dispose();
        }

        /// The user's last moment in a part. FFmpeg writes on for a while after it is told to stop (Pack cuts that off),
        /// but only as far as the last picture it was given: a still screen needs one now.
        void End(Part p)
        {
            p.Ended = Clock();
            nudge.Rest();
            nudge.Flip();
            Thread.Sleep(30);
            nudge.Flip();
            nudge.Hide();
        }

        /// Closes a part; picture and sound are asked at once, so they end together.
        static void Close(Part p)
        {
            AskToStop(p.Video);
            StopProcess(p.Sound);
            StopProcess(p.Video);
            p.Closed.Set();
        }

        /// The sound's place against the pictures, as FFmpeg input options: later sound waits, earlier sound is cut.
        internal static string MicOffset(double videoStart, double micStart)
        {
            double d = videoStart > 0 && micStart > 0 ? micStart - videoStart : 0;
            return (d >= 0 ? "-itsoffset " : "-ss ") + Math.Abs(d).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + " ";
        }

        void Fail()
        {
            string err;
            lock (log) err = log.ToString().Trim();
            var lines = err.Split('\n');
            if (nudge != null) { nudge.Close(); nudge = null; }
            Cleanup();
            if (Finished != null) Finished();
            Say(S.T("failed"), lines.Length > 0 && lines[lines.Length - 1].Length > 0 ? lines[lines.Length - 1] : "FFmpeg", true);
        }

        public void Stop(bool open = false)
        {
            if (stopping) return;
            stopping = true;
            if (notice != null)      // stopped before it began
            {
                notice.Close();
                Cleanup();
                if (Finished != null) Finished();
                return;
            }
            var last = part;
            part = null;
            if (last != null) End(last);
            if (bar != null) { bar.Close(); bar = null; }
            if (outline != null) { outline.Close(); outline = null; }
            if (halo != null) { halo.Close(); halo = null; }
            if (nudge != null) { nudge.Close(); nudge = null; }
            Program.RunWorker(() =>
            {
                try
                {
                    if (last != null) Close(last);
                    foreach (var p in parts) p.Closed.WaitOne(20000);
                    Save();
                    if (!open) return new OpResult { Outputs = { dest } };
                    Reveal(dest);
                    return new OpResult { Outputs = { dest }, Quiet = true };
                }
                finally { Cleanup(); }
            }, false);
            if (Finished != null) Finished();
        }

        static bool HasData(string file) { return File.Exists(file) && new FileInfo(file).Length > 0; }

        /// The recording is written as MKV (safe if anything stops it midway), then moved into an MP4 that every phone
        /// and website plays; several parts are put one after the other, without encoding again.
        void Save()
        {
            var good = parts.Where(p => HasData(p.VideoFile)).ToList();
            if (good.Count == 0) throw new Exception(S.T("failed"));
            if (good.Count == 1) { Pack(good[0], dest, false); return; }
            bool sound = good.Any(p => HasData(p.SoundFile));
            var list = new List<string>();
            foreach (var p in good)
            {
                string name = "part" + list.Count + ".mp4";
                Pack(p, Path.Combine(tmpDir, name), sound);
                list.Add("file '" + name + "'");
            }
            string listFile = Path.Combine(tmpDir, "parts.txt");
            File.WriteAllLines(listFile, list);     // plain ASCII names, read from the list's own folder
            Ops.Ffmpeg("-f concat -safe 0 -i " + Ops.Q(listFile) + " -map 0 -c copy -movflags +faststart " + Ops.Q(dest), dest);
        }

        /// One part as an MP4. needSound: silence takes the place of a missing sound, as all the parts must be alike.
        void Pack(Part p, string to, bool needSound)
        {
            string end = " -movflags +faststart " + Ops.Q(to);
            if (p.VideoStart > 0 && p.Ended > p.VideoStart + 0.1)
                end = " -t " + (p.Ended - p.VideoStart).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + end;
            if (HasData(p.SoundFile))
            {
                try
                {
                    Ops.Ffmpeg("-i " + Ops.Q(p.VideoFile) + " " + MicOffset(p.VideoStart, p.SoundStart) + "-i " + Ops.Q(p.SoundFile) + " -map 0:v -map 1:a -c copy" + end, to);
                    return;
                }
                catch { Ops.TryDelete(to); }     // unusable sound: keep the video
            }
            if (needSound)
                Ops.Ffmpeg("-i " + Ops.Q(p.VideoFile) + " -f lavfi -i anullsrc=r=48000:cl=stereo -map 0:v -map 1:a -c:v copy -c:a aac -b:a 160k -shortest" + end, to);
            else Ops.Ffmpeg("-i " + Ops.Q(p.VideoFile) + " -c copy" + end, to);
        }

        void Cleanup() { Ops.TryDelete(tmpDir); }

        public static string LastMessage;   // self-test: what would have been shown

        static void Say(string title, string text, bool warning)
        {
            LastMessage = title + ": " + text;
            if (Program.App != null) Program.App.Notify(title, text, null, warning ? ToolTipIcon.Warning : ToolTipIcon.None);
        }
    }

    /// The fastest H.264 encoder this PC has: the graphics card's when it works, otherwise a light software one.
    /// Quality: "high" (bigger file), "medium" or "small" (smaller file).
    static class Encoder
    {
        static string chosen;   // the encoder name that worked

        public static int Level(string quality) { return quality == "high" ? 18 : quality == "small" ? 30 : 23; }

        static string For(string name, int q)
        {
            switch (name)
            {
                case "h264_nvenc": return "h264_nvenc -preset p4 -bf 0 -rc vbr -cq " + q + " -b:v 0";
                case "h264_qsv": return "h264_qsv -global_quality " + q;
                case "h264_amf": return "h264_amf -quality balanced -rc cqp -qp_i " + (q - 1) + " -qp_p " + (q + 1);
                default: return "libx264 -preset veryfast -crf " + q;
            }
        }

        public static string Args(string quality)
        {
            int q = Level(quality);
            if (chosen != null) return For(chosen, q);
            foreach (var name in new[] { "h264_nvenc", "h264_qsv", "h264_amf" })
            {
                string log;
                int code = Ops.Run(Engines.Ffmpeg, "-hide_banner -loglevel error -f lavfi -i color=s=256x256:d=0.2 -frames:v 3 -c:v " + For(name, 23) + " -f null -", out log);
                if (code == 0) { chosen = name; return For(name, q); }
            }
            chosen = "libx264";
            return For(chosen, q);
        }
    }

    /// Exclude a window from screenshots and screen recordings (Windows 10 2004 and later).
    static class CaptureExclusion
    {
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint affinity);
        public static void Apply(IntPtr h) { try { SetWindowDisplayAffinity(h, 0x11); } catch { } }
    }

    /// NVIDIA's own recorder (NVIDIA App, or GeForce Experience before it). It refuses to record the desktop, and ends
    /// a recording under way, while any window on the screen is hidden from recordings.
    static class NvidiaRecorder
    {
        internal static bool? Pretend;   // self-test

        public static bool Present
        {
            get
            {
                if (Pretend.HasValue) return Pretend.Value;
                foreach (var name in new[] { "NVIDIA Overlay", "NVIDIA Share" })
                {
                    var found = Process.GetProcessesByName(name);
                    foreach (var p in found) p.Dispose();
                    if (found.Length > 0) return true;
                }
                return false;
            }
        }
    }

    /// Shown for a moment before a recording that has no bar: the keys that pause and end it.
    class RecordNotice : Form
    {
        readonly System.Windows.Forms.Timer end = new System.Windows.Forms.Timer { Interval = 1300 };
        readonly List<string[]> rows = new List<string[]>();     // what a key does, the key
        static readonly Font Big = new Font("Segoe UI Semibold", 13f);
        readonly int keyW, textW;

        public RecordNotice(Rectangle area)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(30, 22, 16);
            if (Settings.ScreenKeys && Settings.HotkeyFull.Length > 0) rows.Add(new[] { S.T("rec_pause"), Settings.HotkeyFull });
            if (Settings.ScreenKeys && Settings.HotkeyStop.Length > 0) rows.Add(new[] { S.T("stop_record"), Settings.HotkeyStop });
            if (rows.Count == 0) rows.Add(new[] { S.T("screen_record"), "" });
            foreach (var r in rows)
            {
                textW = Math.Max(textW, TextRenderer.MeasureText(r[0], Big).Width);
                keyW = Math.Max(keyW, r[1].Length > 0 ? TextRenderer.MeasureText(r[1], Big).Width : 0);
            }
            Size = new Size(82 + keyW + 14 + textW + 18, 84);
            var scr = Screen.FromRectangle(area).WorkingArea;
            Location = new Point(scr.X + (scr.Width - Width) / 2, scr.Y + 24);
            using (var gp = Theme.Round(new RectangleF(0, 0, Width, Height), 16)) Region = new Region(gp);
            // out of sight first: Windows fades a closing window out, and the recording would open with it
            end.Tick += (s, e) => { if (Opacity > 0) { Opacity = 0; end.Interval = 300; } else Close(); };
            end.Start();
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void Dispose(bool disposing) { if (disposing) end.Dispose(); base.Dispose(disposing); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = Art.RecordingFruit(52)) g.DrawImage(b, S.Rtl ? Width - 70 : 18, 16, 52, 52);
            var f = TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter | (S.Rtl ? TextFormatFlags.Right : TextFormatFlags.Left);
            for (int i = 0; i < rows.Count; i++)
            {
                int y = rows.Count == 1 ? 26 : 10 + i * 32;
                int kx = S.Rtl ? Width - 82 - keyW : 82, tx = S.Rtl ? 18 : 82 + keyW + 14;
                TextRenderer.DrawText(g, rows[i][1], Big, new Rectangle(kx, y, keyW, 32), Theme.Warm1, f);
                TextRenderer.DrawText(g, rows[i][0], Big, new Rectangle(tx, y, textW, 32), Color.White, f | (S.Rtl ? TextFormatFlags.RightToLeft : 0));
            }
        }
    }

    /// The small bar during a recording: a red dot (amber in a pause), the time, Pause and Stop.
    class RecordBar : Form
    {
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer { Interval = 250 };
        readonly Label time;

        static string StopText { get { return "■  " + S.T("stop_record"); } }
        /// The Stop button is as wide as its text in the user's language, and the bar as wide as that needs.
        static int StopWidth { get { return Math.Max(96, TextRenderer.MeasureText(StopText, Theme.ButtonFont).Width + 22); } }
        static Size BarSize { get { return new Size(156 + StopWidth, 44); } }

        /// A place on the screen outside the recorded area: above it, below, beside it, or on another screen.
        /// False when there is none; at is then the top of the screen, over the area.
        public static bool Place(Rectangle area, out Point at)
        {
            var scr = Screen.FromRectangle(area).WorkingArea;
            var keep = Rectangle.Inflate(area, 4, 4);
            var bar = BarSize;
            int w = bar.Width, h = bar.Height;
            int x = Math.Max(scr.Left, Math.Min(scr.Right - w, area.X + (area.Width - w) / 2));
            int y = Math.Max(scr.Top, Math.Min(scr.Bottom - h, area.Y));
            var spots = new List<Point>
            {
                new Point(x, area.Y - h - 8), new Point(x, area.Bottom + 8),
                new Point(area.Right + 8, y), new Point(area.X - w - 8, y),
            };
            foreach (var other in Screen.AllScreens)
                spots.Add(new Point(other.WorkingArea.X + (other.WorkingArea.Width - w) / 2, other.WorkingArea.Y + 8));
            foreach (var p in spots)
            {
                at = p;
                var r = new Rectangle(p, bar);
                if (!r.IntersectsWith(keep) && Array.Exists(Screen.AllScreens, s => s.WorkingArea.Contains(r))) return true;
            }
            at = new Point(x, scr.Top + 8);
            return false;
        }

        static readonly Color Red = Color.FromArgb(230, 40, 40), Amber = Color.FromArgb(255, 176, 32);

        public RecordBar(Point at, bool hide, Func<TimeSpan> length, Func<bool> paused, Action pause, Action stop)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(30, 22, 16);
            Size = BarSize;
            Location = at;

            var dot = new Panel { Size = new Size(12, 12), Location = new Point(16, 16), BackColor = Red };
            using (var gp = new GraphicsPath()) { gp.AddEllipse(0, 0, 12, 12); dot.Region = new Region(gp); }
            time = new Label { AutoSize = false, Size = new Size(70, 44), Location = new Point(34, 0), ForeColor = Color.White, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Consolas", 12f) };
            var stopBtn = Theme.MakeButton(StopText, true);
            stopBtn.Size = new Size(StopWidth, 32);
            stopBtn.Location = new Point(Width - StopWidth - 6, 6);
            stopBtn.Click += (s, e) => stop();
            var pauseBtn = new PauseButton { Size = new Size(36, 32), Location = new Point(stopBtn.Left - 40, 6) };
            pauseBtn.Click += (s, e) => pause();
            Controls.AddRange(new Control[] { dot, time, pauseBtn, stopBtn });
            var tips = new ToolTip();
            Func<string, string> key = k => Settings.ScreenKeys && k.Length > 0 ? "  " + k : "";
            tips.SetToolTip(stopBtn, S.T("stop_record") + key(Settings.HotkeyStop));
            bool? shown = null;
            EventHandler show = (s, e) =>
            {
                var t = length();
                bool p = paused();
                time.Text = ((int)t.TotalMinutes).ToString("00") + ":" + t.Seconds.ToString("00");
                dot.BackColor = p ? Amber : Red;
                dot.Visible = p || t.Milliseconds < 600;   // gentle blink
                if (shown == p) return;
                shown = p;
                pauseBtn.Paused = p;
                pauseBtn.AccessibleName = S.T(p ? "rec_resume" : "rec_pause");
                tips.SetToolTip(pauseBtn, pauseBtn.AccessibleName + key(Settings.HotkeyFull));
            };
            show(null, null);
            tick.Tick += show;
            tick.Start();
            Disposed += (s, e) => tips.Dispose();
            if (hide) HandleCreated += (s, e) => CaptureExclusion.Apply(Handle);
            using (var gp = Theme.Round(new RectangleF(0, 0, Width, Height), 12)) Region = new Region(gp);
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void Dispose(bool disposing) { if (disposing) tick.Dispose(); base.Dispose(disposing); }
    }

    /// Makes the screen draw itself again without anything to see: one all but transparent pixel comes or goes.
    /// Windows hands a recorder a new picture only when the screen changes, so on a still one the first picture could
    /// take seconds to come, and the last still seconds were missing from the video.
    class ScreenNudge : Form
    {
        public ScreenNudge(Rectangle area)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Opacity = 0.01;
            MinimumSize = new Size(1, 1);
            Bounds = new Rectangle(area.X, area.Y, 1, 1);
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x20 | 0x80000 | 0x80 | 0x08000000; return cp; }   // transparent, layered, tool window, no activate
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        public void Flip() { Visible = !Visible; if (Visible) Update(); }

        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
        PictureClock beat;

        /// Keeps new pictures coming while nothing on the screen moves. Without them FFmpeg fills a still time up in one
        /// go when the next picture comes (2.5 s are 600 pictures, over half a second of work), and what the pointer does
        /// meanwhile is lost: it stood still in the video and then leapt across the screen.
        public void Beat()
        {
            if (beat != null) return;
            if (!Visible) Flip();
            IntPtr h = Handle;
            byte alpha = 2;
            var since = Stopwatch.StartNew();
            beat = new PictureClock(() =>
            {
                if (since.ElapsedMilliseconds < 12) return;
                since.Restart();
                alpha ^= 1;                              // 2 or 3 of 255 on one pixel: a change for Windows, not for the eye
                SetLayeredWindowAttributes(h, 0, alpha, 2);
            });
        }

        public void Rest() { if (beat != null) { beat.Dispose(); beat = null; } }
        protected override void Dispose(bool disposing) { if (disposing) Rest(); base.Dispose(disposing); }
    }

    /// Runs a step before every picture the screen shows (240 a second on a 240 Hz one), on a thread of its own: a
    /// window's timer comes about 60 times a second, and later still when the program is busy. The step may only use
    /// calls that don't wait for the window's thread.
    sealed class PictureClock : IDisposable
    {
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        readonly Thread thread;
        volatile bool stop;

        public PictureClock(Action step)
        {
            thread = new Thread(() =>
            {
                var sw = new Stopwatch();
                while (!stop)
                {
                    sw.Restart();
                    if (DwmFlush() != 0) Thread.Sleep(8);
                    else if (sw.ElapsedMilliseconds < 1) Thread.Sleep(1);     // it didn't wait: never spin
                    try { if (!stop) step(); } catch { }                       // one step missed is no reason to lose the recording
                }
            }) { IsBackground = true, Priority = ThreadPriority.Highest };
            thread.Start();
        }

        public void Dispose() { stop = true; thread.Join(1000); }
    }

    /// Two bars, or a triangle while the recording is paused.
    class PauseButton : Button
    {
        bool paused;
        public bool Paused { get { return paused; } set { paused = value; Invalidate(); } }

        public PauseButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = Color.FromArgb(62, 48, 38);
            FlatAppearance.MouseOverBackColor = Color.FromArgb(84, 66, 53);
            FlatAppearance.MouseDownBackColor = Color.FromArgb(50, 38, 30);
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            float cx = Width / 2f, cy = Height / 2f;
            if (paused)
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillPolygon(Brushes.White, new[] { new PointF(cx - 5, cy - 7), new PointF(cx + 7, cy), new PointF(cx - 5, cy + 7) });
            }
            else
            {
                g.FillRectangle(Brushes.White, cx - 6, cy - 7, 4, 14);
                g.FillRectangle(Brushes.White, cx + 2, cy - 7, 4, 14);
            }
        }
    }

    /// A thin outline just outside the area being recorded; clicks go through it. Around a whole screen it would only
    /// be drawn past the edges, and Windows takes the taskbar away for a window that large (as for a film): there it
    /// is a single see-through pixel.
    class RecordOutline : Form
    {
        readonly bool whole;

        public RecordOutline(Rectangle area)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            var around = Rectangle.Inflate(area, 3, 3);
            whole = Array.Exists(Screen.AllScreens, s => around.Contains(s.Bounds));
            MinimumSize = new Size(1, 1);
            Bounds = whole ? new Rectangle(area.X, area.Y, 1, 1) : around;
            BackColor = Color.Magenta;
            TransparencyKey = Color.Magenta;
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= 0x20 | 0x80000 | 0x80; return cp; }   // transparent, layered, tool window
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (whole) return;
            using (var p = new Pen(Color.FromArgb(230, 40, 40), 3) { DashStyle = DashStyle.Dash })
                e.Graphics.DrawRectangle(p, 1, 1, Width - 3, Height - 3);
        }
    }

    /// A yellow circle that follows the pointer and rings on each click, while recording. It is an ordinary
    /// see-through window on top of everything, so it shows up in the video; clicks pass through it.
    class CursorHalo : Form
    {
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

        readonly bool halo, clicks;
        readonly float sc;
        readonly int size;
        PictureClock clock;
        IntPtr window;
        bool drawnPlain;      // what is drawn now is the circle alone: to follow the pointer it only has to move
        readonly List<KeyValuePair<int, bool>> rings = new List<KeyValuePair<int, bool>>();   // start time, right button
        const int RingMs = 450;
        bool wasLeft, wasRight, heldDrawn;
        Point lastAt = new Point(int.MinValue, int.MinValue);

        public CursorHalo(bool halo, bool clicks)
        {
            this.halo = halo;
            this.clicks = clicks;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            sc = Native.ScaleAt(Cursor.Position);
            size = (int)(100 * sc);
            Bounds = new Rectangle(Cursor.Position.X - size / 2, Cursor.Position.Y - size / 2, size, size);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8 | 0x08000000;   // layered, click-through, tool window, topmost, no activate
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnShown(EventArgs e) { base.OnShown(e); window = Handle; Step(); clock = new PictureClock(Step); }
        protected override void Dispose(bool disposing) { if (disposing && clock != null) { clock.Dispose(); clock = null; } base.Dispose(disposing); }

        internal static Point? TestAt;   // self-test: a fixed spot instead of the real pointer

        /// Self-test: as if the button had just been pressed.
        internal void TestClick(bool right) { lock (rings) { rings.Add(new KeyValuePair<int, bool>(Environment.TickCount, right)); lastAt = new Point(int.MinValue, 0); } }

        void Step() { lock (rings) Follow(); }

        void Follow()
        {
            bool left = (GetAsyncKeyState(SystemInformation.MouseButtonsSwapped ? 0x02 : 0x01) & 0x8000) != 0;
            bool right = (GetAsyncKeyState(SystemInformation.MouseButtonsSwapped ? 0x01 : 0x02) & 0x8000) != 0;
            if (clicks)
            {
                if (left && !wasLeft) rings.Add(new KeyValuePair<int, bool>(Environment.TickCount, false));
                if (right && !wasRight) rings.Add(new KeyValuePair<int, bool>(Environment.TickCount, true));
            }
            wasLeft = left; wasRight = right;
            int now = Environment.TickCount;
            rings.RemoveAll(r => now - r.Key >= RingMs);
            bool held = clicks && (left || right);
            Point at = TestAt ?? Cursor.Position;
            if (at == lastAt && rings.Count == 0 && held == heldDrawn) return;   // nothing changed
            lastAt = at;
            heldDrawn = held;
            bool plain = rings.Count == 0 && !held;
            if (plain && drawnPlain)
            {
                var to = new Native.POINT(at.X - size / 2, at.Y - size / 2);
                Native.MoveLayeredWindow(window, IntPtr.Zero, ref to, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero, 0);
                return;
            }
            Draw(at, now, held, left);
            drawnPlain = plain;
        }

        void Draw(Point at, int now, bool held, bool left)
        {
            using (var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    float c = size / 2f;
                    if (halo)
                    {
                        float r = 22 * sc;
                        using (var b = new SolidBrush(Color.FromArgb(105, 255, 221, 0))) g.FillEllipse(b, c - r, c - r, 2 * r, 2 * r);
                        using (var p = new Pen(Color.FromArgb(210, 255, 190, 0), 2 * sc)) g.DrawEllipse(p, c - r, c - r, 2 * r, 2 * r);
                    }
                    if (held)
                    {
                        float r = 9 * sc;
                        var col = left ? Color.FromArgb(150, 255, 122, 36) : Color.FromArgb(150, 40, 140, 255);
                        using (var b = new SolidBrush(col)) g.FillEllipse(b, c - r, c - r, 2 * r, 2 * r);
                    }
                    foreach (var ring in rings)
                    {
                        float t = Math.Min(1f, (now - ring.Key) / (float)RingMs);
                        float r = (12 + 32 * t) * sc;
                        int a = (int)(235 * (1 - t));
                        var col = ring.Value ? Color.FromArgb(a, 40, 140, 255) : Color.FromArgb(a, 255, 122, 36);
                        using (var p = new Pen(col, 3.5f * sc)) g.DrawEllipse(p, c - r, c - r, 2 * r, 2 * r);
                    }
                }
                Apply(bmp, new Point(at.X - size / 2, at.Y - size / 2));
            }
        }

        void Apply(Bitmap bmp, Point topLeft)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr mem = Native.CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(mem, hbmp);
            try
            {
                var sz = new Native.SIZE(bmp.Width, bmp.Height);
                var src = new Native.POINT(0, 0);
                var dst = new Native.POINT(topLeft.X, topLeft.Y);
                var blend = new Native.BLENDFUNCTION { BlendOp = Native.AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = Native.AC_SRC_ALPHA };
                Native.UpdateLayeredWindow(window, screen, ref dst, ref sz, mem, ref src, 0, ref blend, Native.ULW_ALPHA);
            }
            finally
            {
                Native.SelectObject(mem, old);
                Native.DeleteObject(hbmp);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    /// The Windows default microphone, by the name FFmpeg's DirectShow input knows it.
    static class Microphone
    {
        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
            int OpenPropertyStore(int access, out IPropertyStore store);
        }

        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            int GetCount(out int n);
            int GetAt(int i, out PropKey key);
            int GetValue(ref PropKey key, out PropVariant value);
        }

        [StructLayout(LayoutKind.Sequential)] struct PropKey { public Guid fmtid; public int pid; }
        [StructLayout(LayoutKind.Explicit)] struct PropVariant { [FieldOffset(0)] public short vt; [FieldOffset(8)] public IntPtr p; [FieldOffset(16)] public IntPtr pad; }

        static string DefaultName()
        {
            try
            {
                var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                IMMDevice dev;
                if (en.GetDefaultAudioEndpoint(1, 0, out dev) != 0 || dev == null) return null;     // capture, console
                IPropertyStore store;
                if (dev.OpenPropertyStore(0, out store) != 0) return null;
                var key = new PropKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };   // friendly name
                PropVariant v;
                if (store.GetValue(ref key, out v) != 0 || v.vt != 31) return null;
                return Marshal.PtrToStringUni(v.p);
            }
            catch { return null; }
        }

        /// The DirectShow name of the default microphone (DirectShow may cut long names), else the first one; null
        /// when the PC has no microphone.
        /// The microphones FFmpeg can record from, by their DirectShow names.
        public static List<string> DshowNames()
        {
            string log;
            var names = new List<string>();
            if (Engines.Ffmpeg == null) return names;
            Ops.Run(Engines.Ffmpeg, "-hide_banner -list_devices true -f dshow -i dummy", out log);
            foreach (var line in log.Split('\n'))
            {
                if (!line.TrimEnd().EndsWith("(audio)", StringComparison.Ordinal)) continue;
                int a = line.IndexOf('"'), b = line.LastIndexOf('"');
                if (a >= 0 && b > a) names.Add(line.Substring(a + 1, b - a - 1));
            }
            return names;
        }

        /// The microphone chosen in Settings when it is still connected, else the Windows default one.
        public static string DshowName(string chosen)
        {
            var names = DshowNames();
            if (names.Count == 0) return null;
            if (!string.IsNullOrEmpty(chosen) && names.Contains(chosen)) return chosen;
            string def = DefaultName();
            if (def != null)
            {
                var hit = names.FirstOrDefault(n => n == def) ?? names.FirstOrDefault(n => def.StartsWith(n, StringComparison.Ordinal) || n.StartsWith(def, StringComparison.Ordinal));
                if (hit != null) return hit;
            }
            return names[0];
        }
    }
}
