// Claude Usage Meter: a desktop widget plus a taskbar (tray) meter for Claude plan usage.
// Refreshes every 60 seconds. Build with build.ps1 (uses the .NET Framework compiler that ships with Windows).
//
// Data sources
//   1. Plan limits: the same endpoint Claude Code's /usage reads (session 5h, weekly, per-model weekly),
//      authenticated with the sign-in Claude Code already keeps in %USERPROFILE%\.claude\.credentials.json.
//      The token is read fresh each refresh, only sent to api.anthropic.com, and never written anywhere.
//   2. Local Claude Code token counts from %USERPROFILE%\.claude\projects\**\*.jsonl (no network).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Claude Usage Meter")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace ClaudeUsageMeter
{
    sealed class Meter
    {
        public string Label;
        public double Pct;
        public DateTime? ResetsAt;
        public Meter(string label, double pct, DateTime? resetsAt) { Label = label; Pct = pct; ResetsAt = resetsAt; }
    }

    sealed class Result
    {
        public List<Meter> Meters;   // null when the plan endpoint could not be read this time
        public string Plan;
        public string Error;
        public bool HasLocal;
        public long Tok5h, Tok7d;
        public int Msg5h;
    }

    static class Util
    {
        public static string ClaudeDir()
        {
            string env = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        }

        public static JavaScriptSerializer Json()
        {
            var j = new JavaScriptSerializer();
            j.MaxJsonLength = int.MaxValue;
            return j;
        }

        public static string ReadShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8)) return sr.ReadToEnd();
        }

        public static Dictionary<string, object> Obj(object o) { return o as Dictionary<string, object>; }

        public static object Get(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) ? v : null;
        }

        public static double? Num(object o)
        {
            if (o == null || o is string || o is bool) return null;
            try { return Convert.ToDouble(o, CultureInfo.InvariantCulture); } catch { return null; }
        }

        public static DateTime? Time(object o)
        {
            string s = o as string;
            if (string.IsNullOrEmpty(s)) return null;
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto)) return dto.LocalDateTime;
            return null;
        }

        public static string Tokens(long n)
        {
            if (n >= 1000000000) return (n / 1e9).ToString("0.0", CultureInfo.CurrentCulture) + "B";
            if (n >= 1000000) return (n / 1e6).ToString("0.0", CultureInfo.CurrentCulture) + "M";
            if (n >= 1000) return (n / 1e3).ToString("0.0", CultureInfo.CurrentCulture) + "K";
            return n.ToString(CultureInfo.CurrentCulture);
        }

        public static readonly Color Green = Color.FromArgb(76, 195, 138);
        public static readonly Color Amber = Color.FromArgb(240, 178, 50);
        public static readonly Color Red = Color.FromArgb(242, 85, 90);

        public static Color Level(double pct) { return pct >= 80 ? Red : pct >= 50 ? Amber : Green; }

        public static string Pct(double p) { return ((int)Math.Round(p)).ToString(CultureInfo.CurrentCulture) + "%"; }

        public static string ResetText(DateTime? r)
        {
            if (!r.HasValue) return "";
            TimeSpan left = r.Value - DateTime.Now;
            if (left.TotalSeconds <= 0) return "resetting now";
            if (left.TotalHours < 24)
            {
                if (left.TotalMinutes < 60) return "resets in " + Math.Max(1, (int)Math.Ceiling(left.TotalMinutes)) + "m";
                return "resets in " + (int)left.TotalHours + "h " + left.Minutes + "m";
            }
            return "resets " + r.Value.ToString("ddd ", CultureInfo.CurrentCulture) + r.Value.ToShortTimeString();
        }

        public static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ---------------------------------------------------------------- plan usage (api.anthropic.com)
    sealed class PlanClient
    {
        const string Url = "https://api.anthropic.com/api/oauth/usage";
        DateTime blockedUntilUtc = DateTime.MinValue;

        static readonly string[][] Known =
        {
            new[] { "five_hour", "Session (5h)" },
            new[] { "seven_day", "Weekly · all models" },
            new[] { "seven_day_opus", "Weekly · Opus" },
            new[] { "seven_day_sonnet", "Weekly · Sonnet" },
        };

        public void Fetch(Result r)
        {
            if (DateTime.UtcNow < blockedUntilUtc)
            {
                r.Error = "Rate limited, retrying at " + blockedUntilUtc.ToLocalTime().ToShortTimeString();
                return;
            }

            string path = Path.Combine(Util.ClaudeDir(), ".credentials.json");
            if (!File.Exists(path)) { r.Error = "No Claude Code sign-in found"; return; }

            var oauth = Util.Obj(Util.Get(Util.Obj(Util.Json().DeserializeObject(Util.ReadShared(path))), "claudeAiOauth"));
            string token = Util.Get(oauth, "accessToken") as string;
            if (string.IsNullOrEmpty(token)) { r.Error = "Not signed in. Log in to Claude Code"; return; }
            string sub = Util.Get(oauth, "subscriptionType") as string;
            if (!string.IsNullOrEmpty(sub)) r.Plan = char.ToUpperInvariant(sub[0]) + sub.Substring(1);

            var req = (HttpWebRequest)WebRequest.Create(Url);
            req.Method = "GET";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            req.Accept = "application/json";
            req.UserAgent = "claude-usage-meter/1.0";
            req.Headers["Authorization"] = "Bearer " + token;
            req.Headers["anthropic-beta"] = "oauth-2025-04-20";

            string body;
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) body = sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                var resp = ex.Response as HttpWebResponse;
                if (resp == null) { r.Error = ex.Status == WebExceptionStatus.Timeout ? "Usage request timed out" : "Offline, can't reach Claude"; return; }
                int code = (int)resp.StatusCode;
                if (code == 401 || code == 403) r.Error = "Sign-in expired. Open Claude Code to refresh it";
                else if (code == 429)
                {
                    int secs;
                    if (!int.TryParse(resp.Headers["Retry-After"], out secs) || secs < 60) secs = 300;
                    blockedUntilUtc = DateTime.UtcNow.AddSeconds(secs);
                    r.Error = "Rate limited, retrying at " + blockedUntilUtc.ToLocalTime().ToShortTimeString();
                }
                else r.Error = "Usage API error " + code;
                resp.Close();
                return;
            }

            var root = Util.Obj(Util.Json().DeserializeObject(body));
            if (root == null) { r.Error = "Unexpected usage response"; return; }

            var list = new List<Meter>();
            var seen = new HashSet<string>();
            foreach (var k in Known)
            {
                seen.Add(k[0]);
                var m = ToMeter(Util.Obj(Util.Get(root, k[0])), k[1]);
                if (m != null) list.Add(m);
            }
            foreach (var kv in root)   // any other limit the API adds later
            {
                if (seen.Contains(kv.Key) || kv.Key == "extra_usage") continue;
                var m = ToMeter(Util.Obj(kv.Value), Pretty(kv.Key));
                if (m != null) list.Add(m);
            }
            var extra = Util.Obj(Util.Get(root, "extra_usage"));
            if (extra != null && true.Equals(Util.Get(extra, "is_enabled")))
            {
                double? p = Util.Num(Util.Get(extra, "utilization"));
                if (p.HasValue) list.Add(new Meter("Extra usage (monthly)", p.Value, null));
            }
            r.Meters = list;
        }

        static Meter ToMeter(Dictionary<string, object> d, string label)
        {
            if (d == null) return null;
            double? u = Util.Num(Util.Get(d, "utilization"));
            if (!u.HasValue) return null;
            return new Meter(label, u.Value, Util.Time(Util.Get(d, "resets_at")));
        }

        static string Pretty(string key)
        {
            string s = key.Replace("seven_day", "Weekly").Replace("five_hour", "5h").Replace('_', ' ');
            if (s.StartsWith("Weekly ")) s = "Weekly · " + s.Substring(7);
            return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s.Substring(1) : key;
        }
    }

    // ---------------------------------------------------------------- local Claude Code token counts
    sealed class LocalScanner
    {
        struct Entry { public DateTime Utc; public long Tokens; }

        readonly Dictionary<string, long> offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>();
        readonly JavaScriptSerializer json = Util.Json();

        public void Fill(Result r)
        {
            string dir = Path.Combine(Util.ClaudeDir(), "projects");
            if (!Directory.Exists(dir)) return;
            DateTime now = DateTime.UtcNow, cutoff = now.AddDays(-7);

            foreach (string f in Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.LastWriteTimeUtc < cutoff) continue;
                    long off;
                    offsets.TryGetValue(f, out off);
                    if (fi.Length < off) off = 0;           // file was rewritten
                    if (fi.Length == off) continue;
                    offsets[f] = ReadFrom(f, off);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            var stale = new List<string>();
            long t5 = 0, t7 = 0; int m5 = 0;
            DateTime c5 = now.AddHours(-5);
            foreach (var kv in entries)
            {
                if (kv.Value.Utc < cutoff) { stale.Add(kv.Key); continue; }
                t7 += kv.Value.Tokens;
                if (kv.Value.Utc >= c5) { t5 += kv.Value.Tokens; m5++; }
            }
            foreach (var k in stale) entries.Remove(k);
            r.HasLocal = true; r.Tok5h = t5; r.Tok7d = t7; r.Msg5h = m5;
        }

        long ReadFrom(string path, long off)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(off, SeekOrigin.Begin);
                long len = fs.Length - off;
                if (len <= 0 || len > 512L * 1024 * 1024) return fs.Length;
                var buf = new byte[len];
                int got = 0;
                while (got < len) { int n = fs.Read(buf, got, (int)(len - got)); if (n <= 0) break; got += n; }
                int last = Array.LastIndexOf(buf, (byte)'\n', got - 1);
                if (last < 0) return off;                    // no complete line yet
                string text = Encoding.UTF8.GetString(buf, 0, last + 1);
                foreach (string line in text.Split('\n'))
                {
                    if (line.IndexOf("\"usage\"", StringComparison.Ordinal) < 0 ||
                        line.IndexOf("\"assistant\"", StringComparison.Ordinal) < 0) continue;
                    Parse(line);
                }
                return off + last + 1;
            }
        }

        void Parse(string line)
        {
            Dictionary<string, object> d;
            try { d = Util.Obj(json.DeserializeObject(line)); } catch { return; }
            var msg = Util.Obj(Util.Get(d, "message"));
            var usage = Util.Obj(Util.Get(msg, "usage"));
            if (usage == null) return;
            DateTime? ts = Util.Time(Util.Get(d, "timestamp"));
            if (!ts.HasValue) return;
            long tok = 0;
            foreach (string k in new[] { "input_tokens", "output_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" })
            {
                double? v = Util.Num(Util.Get(usage, k));
                if (v.HasValue) tok += (long)v.Value;
            }
            string id = (Util.Get(msg, "id") as string) ?? (Util.Get(d, "uuid") as string) ?? line.GetHashCode().ToString();
            entries[id] = new Entry { Utc = ts.Value.ToUniversalTime(), Tokens = tok };  // streaming repeats the id; keep the latest
        }
    }

    // ---------------------------------------------------------------- settings
    sealed class Settings
    {
        public int X = int.MinValue, Y = int.MinValue, Opacity = 95;
        public bool TopMost, Locked, ShowWidget = true, ShowLocal = true;

        static string FilePath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClaudeUsageMeter", "settings.ini");
            }
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string raw in File.ReadAllLines(FilePath))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = raw.Substring(0, eq).Trim(), v = raw.Substring(eq + 1).Trim();
                    int i; bool b;
                    switch (k)
                    {
                        case "X": if (int.TryParse(v, out i)) s.X = i; break;
                        case "Y": if (int.TryParse(v, out i)) s.Y = i; break;
                        case "Opacity": if (int.TryParse(v, out i)) s.Opacity = Math.Max(30, Math.Min(100, i)); break;
                        case "TopMost": if (bool.TryParse(v, out b)) s.TopMost = b; break;
                        case "Locked": if (bool.TryParse(v, out b)) s.Locked = b; break;
                        case "ShowWidget": if (bool.TryParse(v, out b)) s.ShowWidget = b; break;
                        case "ShowLocal": if (bool.TryParse(v, out b)) s.ShowLocal = b; break;
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, string.Format(CultureInfo.InvariantCulture,
                    "X={0}\r\nY={1}\r\nOpacity={2}\r\nTopMost={3}\r\nLocked={4}\r\nShowWidget={5}\r\nShowLocal={6}\r\n",
                    X, Y, Opacity, TopMost, Locked, ShowWidget, ShowLocal));
            }
            catch { }
        }
    }

    static class AutoStart
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "ClaudeUsageMeter";
        static string Cmd { get { return "\"" + Application.ExecutablePath + "\""; } }

        public static bool Enabled
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(Key))
                    return k != null && string.Equals(k.GetValue(Name) as string, Cmd, StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (value) k.SetValue(Name, Cmd); else k.DeleteValue(Name, false);
                }
            }
        }
    }

    // ---------------------------------------------------------------- desktop widget
    sealed class Widget : Form
    {
        static readonly Color Bg = Color.FromArgb(28, 28, 32);
        static readonly Color Track = Color.FromArgb(52, 52, 58);
        static readonly Color Fg = Color.FromArgb(236, 236, 240);
        static readonly Color Sub = Color.FromArgb(150, 150, 160);
        static readonly Color Line = Color.FromArgb(48, 48, 54);

        readonly Font fTitle = new Font("Segoe UI Semibold", 10f);
        readonly Font fLabel = new Font("Segoe UI", 9f);
        readonly Font fPct = new Font("Segoe UI Semibold", 9.5f);
        readonly Font fSmall = new Font("Segoe UI", 7.75f);

        public List<Meter> Meters;
        public string Plan, Status;
        public bool StatusIsError, ShowLocal = true, HasLocal;
        public long Tok5h, Tok7d;
        public Action Moved;
        public bool Locked;

        public Widget()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Claude Usage";
            BackColor = Bg;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        float S { get { using (var g = CreateGraphics()) return g.DpiX / 96f; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80;          // WS_EX_TOOLWINDOW: no Alt+Tab entry
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int round = 2; DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }   // Windows 11 rounded corners
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || Locked) return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);   // drag by the caption
            if (Moved != null) Moved();
        }

        public void Relayout()
        {
            float s = S;
            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp))
            {
                bmp.SetResolution(96 * s, 96 * s);
                int h = (int)Math.Ceiling(Render(g, s, false, (int)(280 * s)));
                ClientSize = new Size((int)(280 * s), h);
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Render(e.Graphics, S, true, ClientSize.Width);
        }

        // Draws the card (or only measures it when draw is false). Returns the height in pixels.
        public float Render(Graphics g, float s, bool draw, int width)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            float pad = 14 * s, w = width, inner = w - 2 * pad, y = pad;

            using (var fg = new SolidBrush(Fg))
            using (var sub = new SolidBrush(Sub))
            {
                if (draw) g.Clear(Bg);

                if (draw)
                {
                    g.DrawString("Claude usage", fTitle, fg, pad, y);
                    if (!string.IsNullOrEmpty(Plan))
                    {
                        SizeF ps = g.MeasureString(Plan, fSmall);
                        var pr = new RectangleF(w - pad - ps.Width - 6 * s, y + 2 * s, ps.Width + 6 * s, ps.Height + 1 * s);
                        using (var path = Util.RoundRect(pr, 4 * s)) using (var b = new SolidBrush(Track)) g.FillPath(b, path);
                        g.DrawString(Plan, fSmall, sub, pr.X + 3 * s, pr.Y + 0.5f * s);
                    }
                }
                y += 26 * s;

                if (Meters == null || Meters.Count == 0)
                {
                    if (draw) g.DrawString(Meters == null ? "Waiting for usage data…" : "No plan limits reported", fLabel, sub, pad, y);
                    y += 22 * s;
                }
                else
                {
                    foreach (var m in Meters)
                    {
                        if (draw)
                        {
                            Color c = Util.Level(m.Pct);
                            g.DrawString(m.Label, fLabel, fg, pad - 1 * s, y);
                            string pt = Util.Pct(m.Pct);
                            SizeF ps = g.MeasureString(pt, fPct);
                            using (var cb = new SolidBrush(c)) g.DrawString(pt, fPct, cb, w - pad - ps.Width + 3 * s, y - 1 * s);

                            var track = new RectangleF(pad, y + 20 * s, inner, 6 * s);
                            using (var path = Util.RoundRect(track, 3 * s)) using (var b = new SolidBrush(Track)) g.FillPath(b, path);
                            float fw = inner * (float)Math.Max(0, Math.Min(1, m.Pct / 100.0));
                            if (fw > 0.5f)
                                using (var path = Util.RoundRect(new RectangleF(pad, track.Y, Math.Max(fw, 6 * s), track.Height), 3 * s))
                                using (var b = new SolidBrush(c)) g.FillPath(b, path);

                            string rt = Util.ResetText(m.ResetsAt);
                            if (rt.Length > 0) g.DrawString(rt, fSmall, sub, pad - 1 * s, y + 28 * s);
                        }
                        y += (m.ResetsAt.HasValue ? 46 : 34) * s;
                    }
                }

                // footer
                y += 2 * s;
                if (draw) using (var p = new Pen(Line, 1)) g.DrawLine(p, pad, y, w - pad, y);
                y += 6 * s;

                if (ShowLocal && HasLocal)
                {
                    if (draw)
                        g.DrawString("Claude Code tokens · 5h " + Util.Tokens(Tok5h) + " · 7d " + Util.Tokens(Tok7d), fSmall, sub, pad - 1 * s, y);
                    y += 16 * s;
                }

                float sh = 16 * s;
                if (!string.IsNullOrEmpty(Status))
                {
                    using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter })
                    {
                        float lineH = fSmall.GetHeight(g);
                        float fit = g.MeasureString(Status, fSmall, (int)(inner + 2 * s), sf).Height;
                        sh = Math.Max(16 * s, Math.Min(fit, lineH * 2) + 2 * s);   // wrap to at most two lines
                        if (draw)
                            using (var b = new SolidBrush(StatusIsError ? Util.Amber : Sub))
                                g.DrawString(Status, fSmall, b, new RectangleF(pad - 1 * s, y, inner + 2 * s, sh), sf);
                    }
                }
                y += sh;
            }
            return y + pad - 4 * s;
        }
    }

    // ---------------------------------------------------------------- tray icon
    static class TrayArt
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public static Bitmap Draw(double? pct, int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                var rect = new RectangleF(0.5f, 0.5f, size - 1, size - 1);
                using (var path = Util.RoundRect(rect, size / 5f))
                {
                    using (var b = new SolidBrush(Color.FromArgb(255, 30, 30, 34))) g.FillPath(b, path);
                    if (pct.HasValue)
                    {
                        float h = (size - 1) * (float)Math.Max(0, Math.Min(1, pct.Value / 100.0));
                        g.SetClip(path);
                        using (var b = new SolidBrush(Color.FromArgb(200, Util.Level(pct.Value))))
                            g.FillRectangle(b, 0, size - h - 0.5f, size, h + 1);
                        g.ResetClip();
                    }
                    using (var p = new Pen(Color.FromArgb(110, 255, 255, 255), Math.Max(1f, size / 24f))) g.DrawPath(p, path);
                }

                string t = pct.HasValue ? ((int)Math.Round(Math.Min(999, pct.Value))).ToString(CultureInfo.InvariantCulture) : "–";
                float fs = size * 0.66f;
                var sf = StringFormat.GenericTypographic;
                Font f = null;
                SizeF ts = SizeF.Empty;
                while (true)
                {
                    if (f != null) f.Dispose();
                    f = new Font("Segoe UI", fs, FontStyle.Bold, GraphicsUnit.Pixel);
                    ts = g.MeasureString(t, f, 1000, sf);
                    if (ts.Width <= size - 2 || fs <= 6) break;
                    fs -= 0.5f;
                }
                float x = (size - ts.Width) / 2f, y = (size - ts.Height) / 2f;
                using (var sh = new SolidBrush(Color.FromArgb(170, 0, 0, 0))) g.DrawString(t, f, sh, x + size / 32f + 0.5f, y + size / 32f + 0.5f, sf);
                g.DrawString(t, f, Brushes.White, x, y, sf);
                f.Dispose();
            }
            return bmp;
        }

        public static Icon Make(double? pct, int size, ref IntPtr handle)
        {
            using (var bmp = Draw(pct, size))
            {
                IntPtr h = bmp.GetHicon();
                if (handle != IntPtr.Zero) DestroyIcon(handle);
                handle = h;
                return Icon.FromHandle(h);
            }
        }
    }

    // ---------------------------------------------------------------- app
    sealed class App : ApplicationContext
    {
        readonly Settings cfg = Settings.Load();
        readonly Widget widget = new Widget();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly PlanClient plan = new PlanClient();
        readonly LocalScanner local = new LocalScanner();
        readonly bool demo;
        int busy;
        IntPtr iconHandle = IntPtr.Zero;

        List<Meter> lastMeters;
        DateTime lastPlanAt;
        string lastPlanName;

        ToolStripMenuItem miShow, miTop, miLock, miLocal, miAuto;

        public App(bool demo)
        {
            this.demo = demo;
            var menu = BuildMenu();

            widget.ContextMenuStrip = menu;
            widget.Locked = cfg.Locked;
            widget.TopMost = cfg.TopMost;
            widget.Opacity = cfg.Opacity / 100.0;
            widget.ShowLocal = cfg.ShowLocal;
            widget.Moved = delegate { cfg.X = widget.Left; cfg.Y = widget.Top; cfg.Save(); };
            widget.Status = "Loading…";
            var unused = widget.Handle;   // create the handle so background results can marshal back
            widget.Relayout();
            PlaceWidget();
            if (cfg.ShowWidget) widget.Show();

            tray.ContextMenuStrip = menu;
            tray.Text = "Claude usage: loading…";
            tray.Icon = TrayArt.Make(null, SystemInformation.SmallIconSize.Width, ref iconHandle);
            tray.MouseClick += delegate (object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) SetWidgetVisible(!widget.Visible); };
            tray.Visible = true;

            timer.Interval = 60 * 1000;
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            SystemEvents.PowerModeChanged += OnPower;
            SystemEvents.DisplaySettingsChanged += OnDisplay;
            Refresh();
        }

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip();
            m.Items.Add("Refresh now", null, delegate { Refresh(); });
            m.Items.Add(new ToolStripSeparator());
            miShow = new ToolStripMenuItem("Show desktop widget", null, delegate { SetWidgetVisible(!widget.Visible); }) { Checked = cfg.ShowWidget };
            miTop = new ToolStripMenuItem("Always on top", null, delegate
            {
                cfg.TopMost = !cfg.TopMost; widget.TopMost = cfg.TopMost; miTop.Checked = cfg.TopMost; cfg.Save();
            }) { Checked = cfg.TopMost };
            miLock = new ToolStripMenuItem("Lock position", null, delegate
            {
                cfg.Locked = !cfg.Locked; widget.Locked = cfg.Locked; miLock.Checked = cfg.Locked; cfg.Save();
            }) { Checked = cfg.Locked };
            var miOpacity = new ToolStripMenuItem("Opacity");
            foreach (int o in new[] { 100, 95, 85, 75, 60 })
            {
                int val = o;
                var it = new ToolStripMenuItem(o + "%", null, delegate { cfg.Opacity = val; widget.Opacity = val / 100.0; cfg.Save(); });
                miOpacity.DropDownItems.Add(it);
            }
            miOpacity.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem it in miOpacity.DropDownItems) it.Checked = it.Text == cfg.Opacity + "%";
            };
            miLocal = new ToolStripMenuItem("Show Claude Code token counts", null, delegate
            {
                cfg.ShowLocal = !cfg.ShowLocal; widget.ShowLocal = cfg.ShowLocal; miLocal.Checked = cfg.ShowLocal; cfg.Save(); widget.Relayout();
            }) { Checked = cfg.ShowLocal };
            miAuto = new ToolStripMenuItem("Start with Windows", null, delegate
            {
                try { AutoStart.Enabled = !AutoStart.Enabled; } catch { }
                miAuto.Checked = SafeAutoStart();
            });
            m.Items.AddRange(new ToolStripItem[] { miShow, miTop, miLock, miOpacity, miLocal, new ToolStripSeparator(), miAuto });
            m.Items.Add("Open usage page on claude.ai", null, delegate
            {
                try { Process.Start("https://claude.ai/settings/usage"); } catch { }
            });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Exit", null, delegate { ExitThread(); });
            m.Opening += delegate { miAuto.Checked = SafeAutoStart(); miShow.Checked = widget.Visible; };
            return m;
        }

        static bool SafeAutoStart() { try { return AutoStart.Enabled; } catch { return false; } }

        void SetWidgetVisible(bool v)
        {
            if (v) { PlaceWidget(); widget.Show(); } else widget.Hide();
            cfg.ShowWidget = v; miShow.Checked = v; cfg.Save();
        }

        void PlaceWidget()
        {
            var pt = new Point(cfg.X, cfg.Y);
            bool onScreen = false;
            if (cfg.X != int.MinValue)
                foreach (var sc in Screen.AllScreens)
                    if (sc.WorkingArea.IntersectsWith(new Rectangle(pt, new Size(Math.Max(40, widget.Width / 2), 30)))) { onScreen = true; break; }
            if (!onScreen)
            {
                var wa = Screen.PrimaryScreen.WorkingArea;
                pt = new Point(wa.Right - widget.Width - 16, wa.Bottom - widget.Height - 16);
            }
            widget.Location = pt;
        }

        void OnPower(object s, PowerModeChangedEventArgs e) { if (e.Mode == PowerModes.Resume) widget.BeginInvoke((Action)Refresh); }
        void OnDisplay(object s, EventArgs e) { widget.BeginInvoke((Action)delegate { widget.Relayout(); PlaceWidget(); }); }

        void Refresh()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                var r = new Result();
                try
                {
                    if (demo) Demo(r);
                    else
                    {
                        try { plan.Fetch(r); } catch (Exception ex) { r.Error = "Couldn't read usage: " + ex.Message; }
                        try { local.Fill(r); } catch { }
                    }
                }
                finally
                {
                    try { widget.BeginInvoke((Action)delegate { Apply(r); Interlocked.Exchange(ref busy, 0); }); }
                    catch { Interlocked.Exchange(ref busy, 0); }
                }
            });
        }

        void Apply(Result r)
        {
            if (r.Meters != null) { lastMeters = r.Meters; lastPlanAt = DateTime.Now; }
            if (r.Plan != null) lastPlanName = r.Plan;

            widget.Meters = lastMeters;
            widget.Plan = lastPlanName;
            widget.HasLocal = r.HasLocal; widget.Tok5h = r.Tok5h; widget.Tok7d = r.Tok7d;
            if (r.Error != null)
            {
                widget.StatusIsError = true;
                widget.Status = lastMeters != null ? r.Error + " · data from " + lastPlanAt.ToShortTimeString() : r.Error;
            }
            else
            {
                widget.StatusIsError = false;
                widget.Status = "Updated " + DateTime.Now.ToShortTimeString() + " · refreshes every minute";
            }
            widget.Relayout();
            if (widget.Visible) KeepOnScreen();

            Meter primary = null, weekly = null;
            if (lastMeters != null)
                foreach (var m in lastMeters)
                {
                    if (primary == null && m.Label.StartsWith("Session")) primary = m;
                    if (weekly == null && m.Label.StartsWith("Weekly")) weekly = m;
                }
            if (primary == null && lastMeters != null && lastMeters.Count > 0) primary = lastMeters[0];

            tray.Icon = TrayArt.Make(primary != null ? (double?)primary.Pct : null, SystemInformation.SmallIconSize.Width, ref iconHandle);
            string tip;
            if (primary != null)
            {
                tip = "Claude " + Util.Pct(primary.Pct) + " session";
                if (weekly != null) tip += ", " + Util.Pct(weekly.Pct) + " week";
                string rt = Util.ResetText(primary.ResetsAt);
                if (rt.Length > 0) tip += "\n" + rt;
                if (r.Error != null) tip += " (stale)";
            }
            else tip = "Claude usage: " + (r.Error ?? "no data");
            tray.Text = tip.Length > 63 ? tip.Substring(0, 62) + "…" : tip;   // NotifyIcon limit
        }

        void KeepOnScreen()
        {
            var wa = Screen.FromControl(widget).WorkingArea;
            int x = Math.Max(wa.Left, Math.Min(widget.Left, wa.Right - widget.Width));
            int y = Math.Max(wa.Top, Math.Min(widget.Top, wa.Bottom - widget.Height));
            if (x != widget.Left || y != widget.Top) widget.Location = new Point(x, y);
        }

        static void Demo(Result r)
        {
            int min = DateTime.Now.Minute;
            r.Plan = "Pro";
            r.Meters = new List<Meter>
            {
                new Meter("Session (5h)", 20 + (min * 13) % 80, DateTime.Now.AddMinutes(133)),
                new Meter("Weekly · all models", 41, DateTime.Now.AddDays(3).Date.AddHours(9)),
                new Meter("Weekly · Opus", 86, DateTime.Now.AddDays(3).Date.AddHours(9)),
            };
            r.HasLocal = true; r.Tok5h = 1234567; r.Tok7d = 18400000;
        }

        protected override void ExitThreadCore()
        {
            SystemEvents.PowerModeChanged -= OnPower;
            SystemEvents.DisplaySettingsChanged -= OnDisplay;
            timer.Stop();
            tray.Visible = false;
            tray.Dispose();
            cfg.Save();
            widget.Close();
            base.ExitThreadCore();
        }

        // --render <dir>: draw the widget and tray icons with demo data to PNG files, then exit (for previews).
        public static void RenderPreview(string dir)
        {
            Directory.CreateDirectory(dir);
            var r = new Result(); Demo(r);
            r.Meters[0].Pct = 42;
            var variants = new[] { "ok", "error" };
            foreach (string v in variants)
            {
                using (var w = new Widget())
                {
                    w.Meters = r.Meters; w.Plan = r.Plan; w.HasLocal = true; w.Tok5h = r.Tok5h; w.Tok7d = r.Tok7d;
                    w.Status = v == "ok" ? "Updated " + DateTime.Now.ToShortTimeString() + " · refreshes every minute"
                                         : "Sign-in expired. Open Claude Code to refresh it · data from 2:31 PM";
                    w.StatusIsError = v != "ok";
                    float s = 1.5f; int width = (int)(280 * s);
                    float h;
                    using (var probe = new Bitmap(1, 1)) { probe.SetResolution(96 * s, 96 * s); using (var g = Graphics.FromImage(probe)) h = w.Render(g, s, false, width); }
                    using (var bmp = new Bitmap(width, (int)Math.Ceiling(h)))
                    {
                        bmp.SetResolution(96 * s, 96 * s);
                        using (var g = Graphics.FromImage(bmp)) w.Render(g, s, true, width);
                        bmp.Save(Path.Combine(dir, "widget-" + v + ".png"), ImageFormat.Png);
                    }
                }
            }
            var vals = new double?[] { null, 7, 42, 67, 93, 100 };
            int[] sizes = { 16, 24, 32 };
            int zoom = 4, gap = 8;
            using (var sheet = new Bitmap(vals.Length * (32 * zoom + gap), sizes.Length * (32 * zoom + gap)))
            using (var g = Graphics.FromImage(sheet))
            {
                g.Clear(Color.FromArgb(32, 32, 32));
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                for (int row = 0; row < sizes.Length; row++)
                    for (int i = 0; i < vals.Length; i++)
                        using (var ic = TrayArt.Draw(vals[i], sizes[row]))
                            g.DrawImage(ic, i * (32 * zoom + gap), row * (32 * zoom + gap), sizes[row] * zoom, sizes[row] * zoom);
                sheet.Save(Path.Combine(dir, "tray-icons.png"), ImageFormat.Png);
            }
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Length >= 2 && args[0] == "--render") { App.RenderPreview(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--scan-local")   // diagnostics: local token totals only, no network
            {
                var sw = Stopwatch.StartNew();
                var r = new Result(); var sc = new LocalScanner(); sc.Fill(r);
                long first = sw.ElapsedMilliseconds; sc.Fill(r);
                File.WriteAllText(args[1], string.Format("5h={0} ({1} msgs) 7d={2} firstScanMs={3} rescanMs={4}",
                    r.Tok5h, r.Msg5h, r.Tok7d, first, sw.ElapsedMilliseconds - first));
                return;
            }
            bool demo = Array.IndexOf(args, "--demo") >= 0;

            bool created;
            using (var mutex = new Mutex(true, demo ? "ClaudeUsageMeter.Demo" : "ClaudeUsageMeter.Single", out created))
            {
                if (!created) return;   // already running
                Application.Run(new App(demo));
            }
        }
    }
}
