using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

namespace Klementina
{
    /// Once a week asks GitHub for the newest Klementina release and, when it is newer than this copy and has its
    /// installer attached, shows a notification that opens the release page. Nothing about the PC or the user is
    /// sent: it is the same request a browser makes to read the page. Off in Settings for anyone who prefers.
    static class UpdateCheck
    {
        const string Api = "https://api.github.com/repos/coregroup2026ah-oss/Klementina/releases/latest";
        static System.Windows.Forms.Timer timer;

        public static void Start(App app)
        {
            timer = new System.Windows.Forms.Timer { Interval = 60 * 1000 };   // first look a minute after start
            timer.Tick += (s, e) =>
            {
                timer.Interval = 6 * 60 * 60 * 1000;                           // then every 6 hours: is a week up?
                if (Settings.CheckUpdates && DateTime.UtcNow - Settings.LastUpdateCheck >= TimeSpan.FromDays(7))
                    CheckInBackground(app);
            };
            timer.Start();
        }

        static void CheckInBackground(App app)
        {
            var ui = SynchronizationContext.Current;
            var th = new Thread(() =>
            {
                string tag, page;
                if (!Latest(out tag, out page)) return;                // offline or GitHub unreachable: try again later
                Settings.LastUpdateCheck = DateTime.UtcNow;
                Settings.Save();
                if (tag == null || !IsNewer(tag)) return;
                ui.Post(_ => app.NotifyLink(S.T("update_title"), S.F("update_available", tag.TrimStart('v', 'V')), page), null);
            }) { IsBackground = true };
            th.Start();
        }

        /// The newest release that has an installer; false when GitHub could not be reached.
        public static bool Latest(out string tag, out string page)
        {
            tag = null; page = null;
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create(Api);
                req.UserAgent = "Klementina-update-check";
                req.Accept = "application/vnd.github+json";
                req.Timeout = 15000;
                string json;
                using (var resp = req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream())) json = r.ReadToEnd();
                var o = new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
                if (o == null) return true;
                var assets = o.ContainsKey("assets") ? o["assets"] as object[] : null;
                bool hasInstaller = assets != null && assets.OfType<Dictionary<string, object>>()
                    .Any(a => a.ContainsKey("name") && Convert.ToString(a["name"]).EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                if (!hasInstaller) return true;                        // a release without its installer is not offered
                tag = Convert.ToString(o["tag_name"]);
                page = Convert.ToString(o["html_url"]);
                return true;
            }
            catch { return false; }
        }

        public static bool IsNewer(string tag)
        {
            Version v;
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out v)) return false;
            var mine = typeof(UpdateCheck).Assembly.GetName().Version;
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build)) > new Version(mine.Major, mine.Minor, Math.Max(0, mine.Build));
        }
    }
}
