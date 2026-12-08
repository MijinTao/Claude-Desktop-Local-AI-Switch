// Claude Desktop Local AI Switch — switches Claude Desktop between Claude models (claude.ai)
// and the local models served by LM Studio.
//
// Local mode = Claude Desktop "third-party inference" (gateway provider), set through the
// documented per-user policy key HKCU\SOFTWARE\Policies\Claude.
// Claude Desktop only accepts model IDs that reference a Claude model, so this app runs a
// small relay on 127.0.0.1 that exposes every LM Studio chat model under a Claude-style alias
// (shown in Claude's model picker with its real name) and forwards requests to LM Studio
// with the real model ID. The app keeps running in the tray while local mode is on.
//
// Build on Windows (no install needed):
//   & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /out:ClaudeDesktopLocalAISwitch.exe /win32icon:icon.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll ClaudeDesktopLocalAISwitch.cs
//
// Command line: --tray (start hidden, relay on if local mode is set) | --status

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ClaudeDesktopLocalAISwitch
{
    // ---------------------------------------------------------------- settings
    static class AppSettings
    {
        const string Path = @"Software\ClaudeDesktopLocalAISwitch";
        const string OldPath = @"Software\ClaudeModelToggle";
        public static string LmStudioUrl
        {
            get { return Get("LmStudioUrl", "http://localhost:1234"); }
            set { Set("LmStudioUrl", value); }
        }
        public static int RelayPort
        {
            get { int p; return int.TryParse(Get("RelayPort", "1235"), out p) ? p : 1235; }
        }
        static string Get(string name, string def)
        {
            foreach (var path in new[] { Path, OldPath })
                using (var k = Registry.CurrentUser.OpenSubKey(path))
                {
                    var v = k == null ? null : k.GetValue(name) as string;
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            return def;
        }
        static void Set(string name, string value)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(Path)) k.SetValue(name, value, RegistryValueKind.String);
        }

        const string RunName = "ClaudeDesktopLocalAISwitch";
        const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public static void SetRunAtStartup(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunPath))
            {
                if (k.GetValue("ClaudeModelToggle") != null) k.DeleteValue("ClaudeModelToggle", false); // old name
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray", RegistryValueKind.String);
                else if (k.GetValue(RunName) != null) k.DeleteValue(RunName, false);
            }
        }
        public static bool RunAtStartup
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RunPath)) return k != null && k.GetValue(RunName) != null; }
        }
    }

    // ------------------------------------------------------------------ config
    static class ClaudeConfig
    {
        const string PolicyPath = @"SOFTWARE\Policies\Claude";
        static readonly string[] Owned = {
            "inferenceProvider", "inferenceGatewayBaseUrl", "inferenceGatewayApiKey",
            "inferenceGatewayAuthScheme", "inferenceModels", "modelDiscoveryEnabled",
            "disableDeploymentModeChooser"
        };

        public static bool IsLocalMode()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(PolicyPath))
                return k != null && string.Equals(k.GetValue("inferenceProvider") as string, "gateway", StringComparison.OrdinalIgnoreCase);
        }

        public static string CurrentDefaultLabel()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(PolicyPath))
            {
                var json = k == null ? null : k.GetValue("inferenceModels") as string;
                if (string.IsNullOrEmpty(json)) return null;
                try
                {
                    var arr = new JavaScriptSerializer().DeserializeObject(json) as object[];
                    if (arr == null || arr.Length == 0) return null;
                    var first = arr[0] as Dictionary<string, object>;
                    if (first == null) return arr[0] as string;
                    return first.ContainsKey("labelOverride") ? first["labelOverride"] as string : first["name"] as string;
                }
                catch { return null; }
            }
        }

        public static bool MachinePolicyPresent()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(PolicyPath))
                    return k != null && k.GetValueNames().Length > 0;
            }
            catch { return false; }
        }

        public static void EnableLocal(string gatewayUrl, IList<string> modelIds)
        {
            var models = modelIds.Select(id => new Dictionary<string, object> {
                { "name", LocalRelay.AliasFor(id) },
                { "labelOverride", id }
            }).ToList();
            string modelsJson = new JavaScriptSerializer().Serialize(models);

            using (var k = Registry.CurrentUser.CreateSubKey(PolicyPath))
            {
                // All values REG_SZ; arrays as JSON strings (per Claude Desktop 3P docs).
                k.SetValue("inferenceProvider", "gateway", RegistryValueKind.String);
                k.SetValue("inferenceGatewayBaseUrl", gatewayUrl, RegistryValueKind.String);
                k.SetValue("inferenceGatewayApiKey", "lm-studio", RegistryValueKind.String);
                k.SetValue("inferenceGatewayAuthScheme", "bearer", RegistryValueKind.String);
                k.SetValue("inferenceModels", modelsJson, RegistryValueKind.String);
                k.SetValue("modelDiscoveryEnabled", "false", RegistryValueKind.String);
                k.SetValue("disableDeploymentModeChooser", "true", RegistryValueKind.String);
            }
            if (!IsLocalMode()) throw new Exception("Could not save the setting to HKCU\\" + PolicyPath + ".");
        }

        public static void EnableClaude()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(PolicyPath, true))
            {
                if (k == null) return;
                foreach (var name in Owned)
                    if (k.GetValue(name) != null) k.DeleteValue(name, false);
                bool empty = k.GetValueNames().Length == 0 && k.GetSubKeyNames().Length == 0;
                k.Close();
                if (empty) Registry.CurrentUser.DeleteSubKey(PolicyPath, false);
            }
        }
    }

    // --------------------------------------------------------------- LM Studio
    class LmModel { public string Id; public string Type; public string State; }

    static class LmStudio
    {
        public static List<LmModel> ListChatModels(string baseUrl)
        {
            using (var wc = new WebClient())
            {
                wc.Encoding = Encoding.UTF8;
                string root = baseUrl.TrimEnd(new[] { '/' });
                string body;
                bool native = true;
                try { body = wc.DownloadString(root + "/api/v0/models"); }
                catch (WebException e)
                {
                    if (e.Response == null) throw;
                    native = false;
                    body = wc.DownloadString(root + "/v1/models");
                }
                var js = new JavaScriptSerializer();
                var obj = js.DeserializeObject(body) as Dictionary<string, object>;
                var data = obj != null && obj.ContainsKey("data") ? obj["data"] as object[] : null;
                var list = new List<LmModel>();
                if (data == null) return list;
                foreach (var m in data.OfType<Dictionary<string, object>>())
                {
                    var lm = new LmModel
                    {
                        Id = m.ContainsKey("id") ? m["id"] as string : null,
                        Type = native && m.ContainsKey("type") ? m["type"] as string : "llm",
                        State = native && m.ContainsKey("state") ? m["state"] as string : ""
                    };
                    if (lm.Id != null && (lm.Type == "llm" || lm.Type == "vlm")) list.Add(lm);
                }
                return list.OrderByDescending(x => x.State == "loaded").ToList();
            }
        }
    }

    // ------------------------------------------------- relay (Claude <-> LM Studio)
    class LocalRelay
    {
        // Neutral IDs: "anthropic/claude-local-<8 hex of SHA-1(id)>". They contain no Claude family
        // name or version, so Claude Desktop neither drops them nor merges them into one model;
        // the real LM Studio name is shown in the picker through labelOverride.
        public const string AliasPrefix = "anthropic/claude-local-";
        public static string AliasFor(string id)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                var h = sha.ComputeHash(Encoding.UTF8.GetBytes(id));
                var sb = new StringBuilder(AliasPrefix);
                for (int i = 0; i < 4; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        readonly int port;
        readonly string lmUrl;
        TcpListener listener;
        volatile bool running;
        Dictionary<string, string> aliasToId = new Dictionary<string, string>();
        DateTime lastRefresh = DateTime.MinValue;
        readonly object gate = new object();
        public string LastError;
        public int Requests;

        public LocalRelay(int port, string lmUrl) { this.port = port; this.lmUrl = lmUrl.TrimEnd(new[] { '/' }); }
        public string BaseUrl { get { return "http://127.0.0.1:" + port; } }
        public bool IsRunning { get { return running; } }

        public void Start()
        {
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.DefaultConnectionLimit = 32;
            listener = new TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); }
            catch (SocketException e)
            {
                throw new Exception("Can't start the relay on port " + port + " (" + e.Message + "). Is another copy of this app already running?");
            }
            running = true;
            var t = new Thread(AcceptLoop) { IsBackground = true, Name = "relay" };
            t.Start();
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch { }
        }

        void AcceptLoop()
        {
            while (running)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { if (!running) return; continue; }
                ThreadPool.QueueUserWorkItem(delegate { Handle(c); });
            }
        }

        Dictionary<string, string> Map(bool force)
        {
            lock (gate)
            {
                if (force || aliasToId.Count == 0 || (DateTime.UtcNow - lastRefresh).TotalSeconds > 30)
                {
                    var m = new Dictionary<string, string>();
                    foreach (var model in LmStudio.ListChatModels(lmUrl))
                    {
                        var a = AliasFor(model.Id);
                        if (!m.ContainsKey(a)) m[a] = model.Id;
                    }
                    aliasToId = m;
                    lastRefresh = DateTime.UtcNow;
                }
                return aliasToId;
            }
        }

        // ---- minimal HTTP/1.1 handling (one request per connection)
        static string ReadLine(Stream s)
        {
            var buf = new List<byte>();
            int b;
            while ((b = s.ReadByte()) != -1)
            {
                if (b == '\n') break;
                if (b != '\r') buf.Add((byte)b);
            }
            if (b == -1 && buf.Count == 0) return null;
            return Encoding.ASCII.GetString(buf.ToArray());
        }

        static void ReadExactly(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n = s.Read(buf, off, count - off);
                if (n <= 0) throw new IOException("Connection closed while reading request body.");
                off += n;
            }
        }

        static byte[] ReadChunked(Stream s)
        {
            var ms = new MemoryStream();
            while (true)
            {
                string line = ReadLine(s);
                if (line == null) break;
                int semi = line.IndexOf(';');
                int size = Convert.ToInt32((semi >= 0 ? line.Substring(0, semi) : line).Trim(), 16);
                if (size == 0) { while (!string.IsNullOrEmpty(ReadLine(s))) { } break; }
                var chunk = new byte[size];
                ReadExactly(s, chunk, size);
                ms.Write(chunk, 0, size);
                ReadLine(s);
            }
            return ms.ToArray();
        }

        static void WriteResponse(Stream s, int code, string reason, string contentType, byte[] body)
        {
            var head = "HTTP/1.1 " + code + " " + reason + "\r\nContent-Type: " + contentType +
                       "\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
            var hb = Encoding.ASCII.GetBytes(head);
            s.Write(hb, 0, hb.Length);
            s.Write(body, 0, body.Length);
            s.Flush();
        }

        static void WriteError(Stream s, int code, string message)
        {
            var js = new JavaScriptSerializer();
            var body = js.Serialize(new Dictionary<string, object> {
                { "type", "error" },
                { "error", new Dictionary<string, object> { { "type", "api_error" }, { "message", message } } }
            });
            WriteResponse(s, code, code == 404 ? "Not Found" : "Bad Gateway", "application/json", Encoding.UTF8.GetBytes(body));
        }

        void Handle(TcpClient client)
        {
            using (client)
            {
                NetworkStream ns = null;
                try
                {
                    ns = client.GetStream();
                    string requestLine = ReadLine(ns);
                    if (string.IsNullOrEmpty(requestLine)) return;
                    var parts = requestLine.Split(' ');
                    string method = parts[0], path = parts.Length > 1 ? parts[1] : "/";
                    var headers = new List<KeyValuePair<string, string>>();
                    string line;
                    while (!string.IsNullOrEmpty(line = ReadLine(ns)))
                    {
                        int i = line.IndexOf(':');
                        if (i > 0) headers.Add(new KeyValuePair<string, string>(line.Substring(0, i).Trim(), line.Substring(i + 1).Trim()));
                    }
                    Func<string, string> H = name => headers.Where(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).FirstOrDefault();

                    byte[] body = new byte[0];
                    string te = H("Transfer-Encoding"), cl = H("Content-Length");
                    if (te != null && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0) body = ReadChunked(ns);
                    else if (cl != null) { int len = int.Parse(cl); body = new byte[len]; ReadExactly(ns, body, len); }

                    Interlocked.Increment(ref Requests);
                    string pathOnly = path.Split('?')[0].TrimEnd(new[] { '/' });

                    // Model list for Claude, under the aliases.
                    if (method == "GET" && pathOnly.EndsWith("/v1/models"))
                    {
                        var data = Map(true).Select(kv => new Dictionary<string, object> {
                            { "id", kv.Key }, { "type", "model" }, { "display_name", kv.Value }, { "created_at", "2026-01-01T00:00:00Z" }
                        }).ToList();
                        var json = new JavaScriptSerializer().Serialize(new Dictionary<string, object> {
                            { "data", data }, { "has_more", false },
                            { "first_id", data.Count > 0 ? data[0]["id"] : null }, { "last_id", data.Count > 0 ? data[data.Count - 1]["id"] : null }
                        });
                        WriteResponse(ns, 200, "OK", "application/json", Encoding.UTF8.GetBytes(json));
                        return;
                    }

                    // Swap alias -> real LM Studio model ID in the request body.
                    if (body.Length > 0)
                    {
                        string text = Encoding.UTF8.GetString(body);
                        text = text.Replace("anthropic\\/claude-local-", AliasPrefix);
                        if (text.IndexOf(AliasPrefix, StringComparison.Ordinal) >= 0)
                        {
                            var map = Map(false);
                            bool hit = map.Keys.Any(a => text.IndexOf("\"" + a + "\"", StringComparison.Ordinal) >= 0);
                            if (!hit) map = Map(true);
                            foreach (var kv in map)
                                text = text.Replace("\"" + kv.Key + "\"", "\"" + kv.Value + "\"");
                            body = Encoding.UTF8.GetBytes(text);
                        }
                    }

                    Forward(ns, method, path, headers, body);
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    try { if (ns != null) WriteError(ns, 502, "LM Studio relay: " + ex.Message); } catch { }
                }
            }
        }

        static readonly HashSet<string> SkipRequestHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Host", "Content-Length", "Connection", "Transfer-Encoding", "Accept-Encoding", "Expect",
            "Keep-Alive", "Proxy-Connection", "Content-Type", "Accept", "User-Agent", "Referer", "Date", "If-Modified-Since", "Range"
        };
        static readonly HashSet<string> SkipResponseHeaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Transfer-Encoding", "Content-Length", "Connection", "Keep-Alive", "Content-Encoding"
        };

        void Forward(NetworkStream ns, string method, string path, List<KeyValuePair<string, string>> headers, byte[] body)
        {
            var req = (HttpWebRequest)WebRequest.Create(lmUrl + path);
            req.Method = method;
            req.Timeout = Timeout.Infinite;
            req.ReadWriteTimeout = 30 * 60 * 1000;
            req.AllowWriteStreamBuffering = true;
            req.AutomaticDecompression = DecompressionMethods.None;
            req.KeepAlive = false;
            foreach (var h in headers)
            {
                if (h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) req.ContentType = h.Value;
                else if (h.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase)) req.Accept = h.Value;
                else if (h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) req.UserAgent = h.Value;
                else if (!SkipRequestHeaders.Contains(h.Key)) { try { req.Headers[h.Key] = h.Value; } catch { } }
            }
            if (body.Length > 0 || method == "POST" || method == "PUT" || method == "PATCH")
            {
                req.ContentLength = body.Length;
                using (var rs = req.GetRequestStream()) rs.Write(body, 0, body.Length);
            }

            HttpWebResponse resp;
            try { resp = (HttpWebResponse)req.GetResponse(); }
            catch (WebException we)
            {
                resp = we.Response as HttpWebResponse;
                if (resp == null) throw new Exception("can't reach LM Studio at " + lmUrl + " (" + we.Message + ")");
            }

            using (resp)
            {
                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 ").Append((int)resp.StatusCode).Append(' ').Append(resp.StatusDescription).Append("\r\n");
                foreach (string key in resp.Headers.AllKeys)
                    if (!SkipResponseHeaders.Contains(key)) sb.Append(key).Append(": ").Append(resp.Headers[key]).Append("\r\n");
                sb.Append("Connection: close\r\n\r\n");
                var hb = Encoding.ASCII.GetBytes(sb.ToString());
                ns.Write(hb, 0, hb.Length);
                ns.Flush();

                using (var rs = resp.GetResponseStream())
                {
                    var buf = new byte[8192];
                    int n;
                    while ((n = rs.Read(buf, 0, buf.Length)) > 0)
                    {
                        ns.Write(buf, 0, n);
                        ns.Flush(); // keep streaming (SSE) responsive
                    }
                }
            }
        }
    }

    // ------------------------------------------------------ Claude Desktop app
    static class ClaudeApp
    {
        public static bool IsWindows { get { return Environment.OSVersion.Platform == PlatformID.Win32NT; } }

        public static void Restart()
        {
            if (!IsWindows) return;
            string exePath = null;
            var procs = Process.GetProcessesByName("claude").ToList();
            foreach (var p in procs)
            {
                try
                {
                    var path = p.MainModule.FileName;
                    if (path.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        path.IndexOf(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase) >= 0)
                        exePath = exePath ?? path;
                }
                catch { }
            }
            foreach (var p in procs) { try { p.CloseMainWindow(); } catch { } }
            Thread.Sleep(2000);
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (!Process.GetProcessesByName("claude").Any()) break;
                try
                {
                    var tk = Process.Start(new ProcessStartInfo("taskkill.exe", "/F /T /IM claude.exe") { UseShellExecute = false, CreateNoWindow = true });
                    tk.WaitForExit(10000);
                }
                catch { }
                foreach (var p in Process.GetProcessesByName("claude")) { try { p.Kill(); } catch { } }
                Thread.Sleep(500);
            }
            int left = Process.GetProcessesByName("claude").Length;
            if (left > 0) throw new Exception("Settings were saved, but " + left + " Claude process(es) could not be closed. Quit Claude from its tray icon (right-click > Quit), then reopen it.");
            Thread.Sleep(1000);

            string aumid = FindAumid();
            if (!string.IsNullOrEmpty(aumid))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "shell:AppsFolder\\" + aumid) { UseShellExecute = true });
                return;
            }
            if (exePath != null) { Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true }); return; }
            throw new Exception("Settings were applied, but Claude couldn't be reopened automatically. Open Claude from the Start menu.");
        }

        static string FindAumid()
        {
            try
            {
                var psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -Command \"(Get-StartApps | Where-Object { $_.Name -eq 'Claude' } | Select-Object -First 1).AppID\"")
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using (var p = Process.Start(psi))
                {
                    string s = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit(10000);
                    return s;
                }
            }
            catch { return null; }
        }
    }

    // ---------------------------------------------------------------- app icon
    static class AppIcon
    {
        static Icon exeIcon;
        static Icon Exe
        {
            get
            {
                if (exeIcon == null)
                {
                    try { exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
                    if (exeIcon == null) exeIcon = SystemIcons.Application;
                }
                return exeIcon;
            }
        }
        public static Icon Large { get { return Exe; } }
        public static Icon Small
        {
            get { try { return new Icon(Exe, SystemInformation.SmallIconSize); } catch { return Exe; } }
        }
    }

    // ------------------------------------------------------------ toggle UI
    class ToggleSwitch : Control
    {
        bool _on;
        public event EventHandler Toggled;
        public bool Checked { get { return _on; } set { _on = value; Invalidate(); } }
        public Color OnColor = Color.FromArgb(217, 119, 87);
        public Color OffColor = Color.FromArgb(120, 120, 128);

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            Size = new Size(76, 38);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            TabStop = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(1, 1, Width - 3, Height - 3);
            int d = r.Height;
            using (var path = new GraphicsPath())
            {
                path.AddArc(r.X, r.Y, d, d, 90, 180);
                path.AddArc(r.Right - d, r.Y, d, d, 270, 180);
                path.CloseFigure();
                using (var b = new SolidBrush(Enabled ? (_on ? OnColor : OffColor) : Color.LightGray)) g.FillPath(b, path);
            }
            int knob = d - 8;
            int x = _on ? r.Right - knob - 4 : r.X + 4;
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, x, r.Y + 4, knob, knob);
            if (Focused && ShowFocusCues) using (var p = new Pen(Color.FromArgb(90, 0, 0, 0)) { DashStyle = DashStyle.Dot }) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); if (Toggled != null) Toggled(this, EventArgs.Empty); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) OnClick(EventArgs.Empty); base.OnKeyDown(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    }

    class MainForm : Form
    {
        readonly ToggleSwitch toggle = new ToggleSwitch();
        readonly Label lblLeft = new Label(), lblRight = new Label(), lblMode = new Label(), lblStatus = new Label(), lblRelay = new Label();
        readonly ComboBox cmbModel = new ComboBox();
        readonly TextBox txtUrl = new TextBox();
        readonly Button btnRefresh = new Button();
        readonly CheckBox chkRestart = new CheckBox(), chkStartup = new CheckBox();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer relayTimer = new System.Windows.Forms.Timer();
        List<LmModel> models = new List<LmModel>();
        LocalRelay relay;
        bool reallyExit, trayHintShown;
        readonly bool startHidden;

        public static float UiFontSize = 9.5f;

        public MainForm(bool startHidden)
        {
            this.startHidden = startHidden;
            Text = "Claude Desktop Local AI Switch";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", UiFontSize);
            // Fonts are in points, so they already follow the display scale; every size below is
            // derived from the font, and layout panels size themselves to their content.
            AutoScaleMode = AutoScaleMode.None;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = Color.FromArgb(250, 249, 245);
            Icon = AppIcon.Large;

            int em = Font.Height;                                  // ~ line height in pixels at the current DPI
            int avg = Math.Max(1, TextRenderer.MeasureText("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ", Font).Width / 52);
            int gap = em / 2;
            Padding = new Padding(em, em - gap / 2, em, em);

            var title = new Label { Text = "Which models should Claude Desktop use?", Font = new Font("Segoe UI Semibold", UiFontSize * 1.25f), AutoSize = true, Margin = new Padding(0, 0, 0, gap) };

            lblLeft.Text = "Claude models"; lblLeft.AutoSize = true; lblLeft.Anchor = AnchorStyles.Right; lblLeft.Margin = new Padding(0, 0, gap, 0);
            lblRight.Text = "Local (LM Studio)"; lblRight.AutoSize = true; lblRight.Anchor = AnchorStyles.Left; lblRight.Margin = new Padding(gap, 0, 0, 0);
            int th = (int)Math.Round(em * 1.6);
            toggle.Size = new Size(th * 2, th); toggle.Anchor = AnchorStyles.None; toggle.Margin = new Padding(0);
            toggle.Toggled += OnToggle;
            var toggleRow = new TableLayoutPanel { ColumnCount = 3, RowCount = 1, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, gap / 2, 0, gap / 2) };
            toggleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            toggleRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            toggleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            toggleRow.Controls.Add(lblLeft, 0, 0); toggleRow.Controls.Add(toggle, 1, 0); toggleRow.Controls.Add(lblRight, 2, 0);

            lblMode.AutoSize = true; lblMode.Anchor = AnchorStyles.None; lblMode.Font = new Font("Segoe UI Semibold", UiFontSize);
            lblMode.Margin = new Padding(0, gap / 2, 0, gap);

            var lblModel = new Label { Text = "Default model:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, gap, 0) };
            cmbModel.DropDownStyle = ComboBoxStyle.DropDownList; cmbModel.Dock = DockStyle.Fill; cmbModel.Margin = new Padding(0, 3, gap, 3);
            btnRefresh.Text = "Refresh"; btnRefresh.AutoSize = true; btnRefresh.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            btnRefresh.Padding = new Padding(gap / 2, 0, gap / 2, 0); btnRefresh.Anchor = AnchorStyles.Left; btnRefresh.Margin = new Padding(0, 2, 0, 2);
            btnRefresh.UseVisualStyleBackColor = true;
            btnRefresh.Click += delegate { RefreshModels(); };

            var lblUrl = new Label { Text = "LM Studio server:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, gap, 0) };
            txtUrl.Dock = DockStyle.Fill; txtUrl.Margin = new Padding(0, 3, 0, 3); txtUrl.Text = AppSettings.LmStudioUrl;

            var grid = new TableLayoutPanel { ColumnCount = 3, RowCount = 2, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, gap) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.Controls.Add(lblModel, 0, 0); grid.Controls.Add(cmbModel, 1, 0); grid.Controls.Add(btnRefresh, 2, 0);
            grid.Controls.Add(lblUrl, 0, 1); grid.Controls.Add(txtUrl, 1, 1); grid.SetColumnSpan(txtUrl, 2);

            chkRestart.Text = "Restart Claude Desktop after switching"; chkRestart.Checked = true; chkRestart.AutoSize = true; chkRestart.Margin = new Padding(0, 0, 0, gap / 3);
            chkStartup.Text = "Start with Windows while local mode is on (required)"; chkStartup.Checked = true; chkStartup.AutoSize = true; chkStartup.Margin = new Padding(0, 0, 0, gap);

            // Width of the content column: wide enough for the title, the checkbox and the controls.
            int contentWidth = new[] {
                title.PreferredSize.Width, chkStartup.PreferredSize.Width, chkRestart.PreferredSize.Width,
                lblUrl.PreferredSize.Width + gap + avg * 30 + btnRefresh.PreferredSize.Width + gap,
                avg * 58
            }.Max();

            lblRelay.AutoSize = true; lblRelay.MaximumSize = new Size(contentWidth, 0); lblRelay.ForeColor = Color.DimGray; lblRelay.Margin = new Padding(0, 0, 0, gap / 3);
            lblStatus.AutoSize = true; lblStatus.MaximumSize = new Size(contentWidth, 0); lblStatus.ForeColor = Color.DimGray; lblStatus.Margin = new Padding(0);
            lblMode.MaximumSize = new Size(contentWidth, 0);

            var root = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Margin = new Padding(0), Padding = new Padding(0) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, contentWidth));
            foreach (Control c in new Control[] { title, toggleRow, lblMode, grid, chkRestart, chkStartup, lblRelay, lblStatus })
            {
                root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                root.Controls.Add(c);
            }
            Controls.Add(root);
            // Reserve room for a two-line status so the window doesn't jump in size.
            lblStatus.MinimumSize = new Size(0, em * 2 + 2);

            // Tray icon: keeps the relay alive when the window is closed.
            tray.Icon = AppIcon.Small;
            tray.Text = "Claude Desktop Local AI Switch";
            var menu = new ContextMenu();
            menu.MenuItems.Add("Open", delegate { ShowFromTray(); });
            menu.MenuItems.Add("Exit", delegate { ExitApp(); });
            tray.ContextMenu = menu;
            tray.DoubleClick += delegate { ShowFromTray(); };

            relayTimer.Interval = 2000;
            relayTimer.Tick += delegate { UpdateRelayLabel(); };
            relayTimer.Start();

            toggle.Checked = ClaudeConfig.IsLocalMode();
            if (toggle.Checked) TryStartRelay(false);
            UpdateModeLabel();
            Shown += delegate { RefreshModels(); };
        }

        protected override void SetVisibleCore(bool value)
        {
            if (startHidden && !IsHandleCreated) { CreateHandle(); value = false; tray.Visible = true; }
            base.SetVisibleCore(value);
        }

        public void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            RefreshModels();
        }

        void ExitApp()
        {
            if (ClaudeConfig.IsLocalMode() &&
                MessageBox.Show(this, "Claude Desktop is set to local models and needs this app running to reach LM Studio.\n\nExit anyway?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;
            reallyExit = true;
            if (relay != null) relay.Stop();
            tray.Visible = false;
            Close();
            Application.Exit();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing && relay != null && relay.IsRunning)
            {
                e.Cancel = true;
                Hide();
                tray.Visible = true;
                if (!trayHintShown) { tray.ShowBalloonTip(4000, "Still running", "Local mode needs this app; it keeps running in the tray.", ToolTipIcon.Info); trayHintShown = true; }
                return;
            }
            if (relay != null) relay.Stop();
            tray.Visible = false;
            base.OnFormClosing(e);
        }

        bool TryStartRelay(bool showErrors)
        {
            if (relay != null && relay.IsRunning) return true;
            try
            {
                relay = new LocalRelay(AppSettings.RelayPort, AppSettings.LmStudioUrl);
                relay.Start();
                tray.Visible = true;
                return true;
            }
            catch (Exception ex)
            {
                relay = null;
                if (showErrors) MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                else lblStatus.Text = ex.Message;
                return false;
            }
        }

        void StopRelay()
        {
            if (relay != null) relay.Stop();
            relay = null;
            tray.Visible = false;
        }

        void UpdateRelayLabel()
        {
            if (relay != null && relay.IsRunning)
                lblRelay.Text = "Relay running: " + relay.BaseUrl.Replace("http://", "") + " → " + AppSettings.LmStudioUrl.Replace("http://", "") + " · " + relay.Requests + " requests" +
                    (string.IsNullOrEmpty(relay.LastError) ? "" : " · last error: " + relay.LastError);
            else
                lblRelay.Text = ClaudeConfig.IsLocalMode() ? "Relay NOT running — Claude can't reach LM Studio." : "Relay off (not needed for Claude models).";
        }

        void UpdateModeLabel()
        {
            bool local = toggle.Checked;
            lblMode.Text = local ? "Currently: local models via LM Studio (default " + (ClaudeConfig.CurrentDefaultLabel() ?? "?") + ")" : "Currently: Claude models (claude.ai)";
            lblMode.ForeColor = local ? toggle.OnColor : Color.FromArgb(60, 60, 60);
            lblLeft.Font = new Font(Font, local ? FontStyle.Regular : FontStyle.Bold);
            lblRight.Font = new Font(Font, local ? FontStyle.Bold : FontStyle.Regular);
            UpdateRelayLabel();
            if (ClaudeConfig.MachinePolicyPresent())
                lblStatus.Text = "Warning: a machine-wide Claude policy (HKLM) exists on this PC, so Claude ignores this app's per-user setting.";
        }

        void RefreshModels()
        {
            Cursor = Cursors.WaitCursor;
            string keep = cmbModel.SelectedItem as string ?? ClaudeConfig.CurrentDefaultLabel();
            cmbModel.Items.Clear();
            try
            {
                models = LmStudio.ListChatModels(txtUrl.Text.Trim());
                foreach (var m in models) cmbModel.Items.Add(m.Id);
                var loaded = models.Where(m => m.State == "loaded").Select(m => m.Id).ToList();
                int idx = loaded.Count > 0 ? cmbModel.Items.IndexOf(loaded[0]) : (keep != null ? cmbModel.Items.IndexOf(keep) : -1);
                if (cmbModel.Items.Count > 0) cmbModel.SelectedIndex = idx >= 0 ? idx : 0;
                lblStatus.Text = "LM Studio is running: " + models.Count + " chat models" +
                    (loaded.Count > 0 ? ", loaded: " + string.Join(", ", loaded) + "." :
                     ", none loaded. Load one, or turn on Just-in-Time model loading in LM Studio's server settings.") +
                    " All of them will appear in Claude's model picker.";
            }
            catch (Exception ex)
            {
                models = new List<LmModel>();
                lblStatus.Text = "Can't reach LM Studio at " + txtUrl.Text + ". Start its server (Developer tab → Start Server). " + ex.Message;
            }
            finally { Cursor = Cursors.Default; UpdateModeLabel(); }
        }

        void OnToggle(object sender, EventArgs e)
        {
            bool wantLocal = !toggle.Checked;
            try
            {
                if (wantLocal)
                {
                    AppSettings.LmStudioUrl = txtUrl.Text.Trim().TrimEnd(new[] { '/' });
                    RefreshModels();
                    if (models.Count == 0) { MessageBox.Show(this, "No LM Studio chat models found. Start LM Studio's server first.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                    string def = cmbModel.SelectedItem as string ?? models[0].Id;
                    if (!Confirm("Switch Claude Desktop to local models (default: " + def + ")?")) return;
                    StopRelay();
                    if (!TryStartRelay(true)) return;
                    var ids = new List<string> { def };
                    ids.AddRange(models.Select(m => m.Id).Where(id => id != def));
                    ClaudeConfig.EnableLocal(relay.BaseUrl, ids);
                    AppSettings.SetRunAtStartup(chkStartup.Checked);
                }
                else
                {
                    if (!Confirm("Switch Claude Desktop back to Claude models?")) return;
                    ClaudeConfig.EnableClaude();
                    AppSettings.SetRunAtStartup(false);
                }
                toggle.Checked = wantLocal;
                UpdateModeLabel();
                if (chkRestart.Checked)
                {
                    lblStatus.Text = "Restarting Claude Desktop…"; Refresh();
                    ClaudeApp.Restart();
                    lblStatus.Text = "Done. Claude Desktop is reopening " + (wantLocal ? "on local models. Keep this app running (it stays in the tray)." : "on Claude models.");
                }
                else lblStatus.Text = "Saved. Fully quit and reopen Claude Desktop to apply.";
                if (!wantLocal) StopRelay();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                toggle.Checked = ClaudeConfig.IsLocalMode();
                UpdateModeLabel();
            }
        }

        bool Confirm(string q)
        {
            string extra = chkRestart.Checked ? "\n\nClaude Desktop will quit and reopen; any running tasks or chats in it will stop." : "";
            return MessageBox.Show(this, q + extra, Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK;
        }
    }

    // ----------------------------------------------------------------- entry
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Contains("--status"))
            {
                Console.WriteLine(ClaudeConfig.IsLocalMode() ? "local (default " + ClaudeConfig.CurrentDefaultLabel() + ")" : "claude");
                return 0;
            }

            bool created;
            using (var mutex = new Mutex(true, "ClaudeDesktopLocalAISwitch_SingleInstance", out created))
            using (var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "ClaudeDesktopLocalAISwitch_Show"))
            {
                if (!created)
                {
                    if (!args.Contains("--tray")) showSignal.Set(); // bring the running copy to the front
                    return 0;
                }
                try { if (ClaudeApp.IsWindows) SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var form = new MainForm(args.Contains("--tray"));
                var waiter = new Thread(() =>
                {
                    while (true)
                    {
                        showSignal.WaitOne();
                        try { form.BeginInvoke((MethodInvoker)form.ShowFromTray); } catch { return; }
                    }
                }) { IsBackground = true };
                waiter.Start();
                Application.Run(form);
                return 0;
            }
        }
    }
}
