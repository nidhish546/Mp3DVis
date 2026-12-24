using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Mp3DVis.Core;

namespace Mp3DVis.Render.Web
{
    /// <summary>
    /// WinForms host for the CesiumJS scene. Exactly ONE WebView2 per control, created once and
    /// never recreated for telemetry; Cesium lives for the lifetime of the control.
    ///
    /// Threading: every public method is safe to call from any thread. WebView2 is UI-thread
    /// affine, so posts are marshalled with BeginInvoke (never Invoke) and coalesced so a
    /// telemetry burst can never queue up a backlog of UI work.
    /// </summary>
    public class Mp3DVisControl : UserControl
    {
        private const string VirtualHost = "mp3d.invalid";

        /// <summary>Diagnostic sink (the plugin routes this into Mission Planner's log).</summary>
        public static Action<string> Log = s => System.Diagnostics.Debug.WriteLine("[Mp3DVis] " + s);

        private readonly WebView2 _web = new WebView2 { Dock = DockStyle.Fill };
        private readonly Label _status = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = System.Drawing.ContentAlignment.MiddleCenter,
            ForeColor = System.Drawing.Color.FromArgb(160, 176, 195),
            BackColor = System.Drawing.Color.FromArgb(16, 21, 27),
            Text = "Starting 3D view…"
        };

        private volatile bool _pageReady;
        private bool _initStarted;
        private int _seq;
        private DateTime _lastReload = DateTime.MinValue;

        // Coalescing: only the newest pose is kept; at most one BeginInvoke is in flight.
        private string _pendingPose;
        private int _postScheduled;

        // Sticky commands are replayed whenever the page (re)loads, so the page never
        // misses home/visibility/camera/link state that was sent before it was ready.
        private readonly Dictionary<string, string> _sticky = new Dictionary<string, string>();
        private readonly object _stickyLock = new object();

        public event Action<string> MessageFromPage;
        public event Action PageReady;
        public bool IsReady => _pageReady;

        public Mp3DVisControl()
        {
            BackColor = System.Drawing.Color.FromArgb(16, 21, 27);
            Controls.Add(_web);
            Controls.Add(_status);
            _status.BringToFront();
        }

        /// <summary>
        /// Make sure WebView2Loader.dll of the right CPU architecture is found. Mission Planner is
        /// AnyCPU (runs 64-bit on x64 Windows), and a loose loader of the wrong architecture next
        /// to the process would otherwise fail with BadImageFormat.
        /// </summary>
        private static void ConfigureLoader(string assemblyDir)
        {
            try
            {
                string rid;
                switch (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture)
                {
                    case System.Runtime.InteropServices.Architecture.X86: rid = "win-x86"; break;
                    case System.Runtime.InteropServices.Architecture.Arm64: rid = "win-arm64"; break;
                    default: rid = "win-x64"; break;
                }
                var dir = Path.Combine(assemblyDir, "runtimes", rid, "native");
                if (File.Exists(Path.Combine(dir, "WebView2Loader.dll")))
                {
                    CoreWebView2Environment.SetLoaderDllFolderPath(dir);
                    Log("WebView2Loader: " + dir);
                }
                else Log("WebView2Loader: runtimes\\" + rid + " not found, using default search");
            }
            catch (Exception ex) { Log("WebView2Loader path not set: " + ex.Message); }
        }

        /// <param name="webRoot">Folder containing index.html, app/, cesium/, assets/aircraft.glb.</param>
        public async Task InitialiseAsync(string webRoot, string userDataFolder = null)
        {
            if (_initStarted) return;           // one WebView2 per control, ever
            _initStarted = true;
            try
            {
                if (!File.Exists(Path.Combine(webRoot, "index.html")))
                    throw new FileNotFoundException("index.html not found under " + webRoot);
                if (!File.Exists(Path.Combine(webRoot, "assets", "aircraft.glb")))
                    throw new FileNotFoundException("assets/aircraft.glb not found under " + webRoot);
                Log("web root: " + webRoot);

                ConfigureLoader(Path.GetDirectoryName(typeof(CoreWebView2Environment).Assembly.Location));

                userDataFolder = userDataFolder ?? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Mp3DVis", "WebView2");
                Directory.CreateDirectory(userDataFolder);

                var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await _web.EnsureCoreWebView2Async(env);
                var c = _web.CoreWebView2;
                Log("WebView2 initialised, runtime " + env.BrowserVersionString);

                // Serve the local folder as https://mp3d.invalid/ - fully offline, no server, no port.
                c.SetVirtualHostNameToFolderMapping(VirtualHost, webRoot, CoreWebView2HostResourceAccessKind.Allow);

                c.Settings.AreDevToolsEnabled = true;
                c.Settings.AreDefaultContextMenusEnabled = false;
                c.Settings.IsStatusBarEnabled = false;
                c.Settings.IsZoomControlEnabled = false;
                c.Settings.IsPinchZoomEnabled = false;
                c.Settings.AreBrowserAcceleratorKeysEnabled = false;

                c.WebMessageReceived += OnWebMessage;
                c.ProcessFailed += OnProcessFailed;
                c.NavigationStarting += (s, e) => _pageReady = false;
                c.NavigationCompleted += (s, e) =>
                {
                    if (e.IsSuccess) { _status.Visible = false; }
                    else ShowStatus("3D page failed to load: " + e.WebErrorStatus);
                    Log("navigation completed: " + (e.IsSuccess ? "ok" : e.WebErrorStatus.ToString()));
                };

                c.Navigate("https://" + VirtualHost + "/index.html");
            }
            catch (WebView2RuntimeNotFoundException)
            {
                Log("WebView2 runtime not installed");
                ShowStatus("Microsoft Edge WebView2 Runtime is not installed.\r\n" +
                           "Install the Evergreen Runtime, then restart Mission Planner.");
            }
            catch (Exception ex)
            {
                Log("3D view failed to start: " + ex);
                ShowStatus("3D view failed to start:\r\n" + ex.Message);
            }
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string msg;
            try { msg = e.TryGetWebMessageAsString(); } catch { return; }
            if (msg == null) return;
            if (msg.IndexOf("\"type\":\"ready\"", StringComparison.Ordinal) >= 0)
            {
                _pageReady = true;
                ReplaySticky();
                try { PageReady?.Invoke(); } catch (Exception ex) { Log("PageReady handler: " + ex.Message); }
            }
            try { MessageFromPage?.Invoke(msg); } catch { /* a bad frame must never take down the host */ }
        }

        private void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            _pageReady = false;
            Log("WebView2 process failed: " + e.ProcessFailedKind);
            // Recover by reloading the SAME WebView2 (never a new instance), at most every 30 s.
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                if ((DateTime.UtcNow - _lastReload).TotalSeconds > 30)
                {
                    _lastReload = DateTime.UtcNow;
                    try { _web.CoreWebView2?.Reload(); Log("reloading 3D page"); return; } catch { }
                }
            }
            ShowStatus("3D renderer stopped (" + e.ProcessFailedKind + "). Mission Planner is unaffected.");
        }

        private void ShowStatus(string text)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke((Action)(() => ShowStatus(text))); } catch { } return; }
            _status.Text = text;
            _status.Visible = true;
            _status.BringToFront();
        }

        /// <summary>Push one pose frame. Any thread. Coalesced: only the newest frame is delivered.</summary>
        public void PushState(VehicleState state)
        {
            if (state == null || !_pageReady) return;
            state.Sequence = Interlocked.Increment(ref _seq);
            Volatile.Write(ref _pendingPose, state.ToJson());
            SchedulePost();
        }

        private void SchedulePost()
        {
            if (Interlocked.Exchange(ref _postScheduled, 1) == 1) return;
            if (!IsHandleCreated || IsDisposed) { _postScheduled = 0; return; }
            try { BeginInvoke((Action)FlushPose); }
            catch { _postScheduled = 0; }
        }

        private void FlushPose()
        {
            Interlocked.Exchange(ref _postScheduled, 0);
            var json = Interlocked.Exchange(ref _pendingPose, null);
            if (json != null) PostRaw(json);
        }

        /// <summary>Send a command. If <paramref name="stickyKey"/> is given it is also replayed after every page (re)load.</summary>
        public void SendCommand(string json, string stickyKey = null)
        {
            if (stickyKey != null) lock (_stickyLock) _sticky[stickyKey] = json;
            if (!_pageReady || IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired) { try { BeginInvoke((Action<string>)PostRaw, json); } catch { } return; }
            PostRaw(json);
        }

        private void ReplaySticky()
        {
            string[] items;
            lock (_stickyLock) { items = new string[_sticky.Count]; _sticky.Values.CopyTo(items, 0); }
            foreach (var j in items) PostRaw(j);
        }

        public void SetCameraMode(string mode) => SendCommand(BridgeMessages.Camera(mode), "camera");
        public void SetVisibilityMode(string mode) => SendCommand(BridgeMessages.Visibility(mode), "visibility");
        public void SetHome(double lat, double lon, double msl) => SendCommand(BridgeMessages.Home(lat, lon, msl), "home");
        public void SetIdlePose(double lat, double lon, double yawRad) => SendCommand(BridgeMessages.IdlePose(lat, lon, yawRad), "idle");
        public void SetLink(bool connected, bool live, double ageSec, string transport) =>
            SendCommand(BridgeMessages.Link(connected, live, ageSec, transport), "link");

        private void PostRaw(string json)
        {
            try { _web.CoreWebView2?.PostWebMessageAsJson(json); }
            catch { /* page reloading or shutting down */ }
        }

        public void OpenDevTools()
        {
            try { _web.CoreWebView2?.OpenDevToolsWindow(); } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pageReady = false;
                try { _web.Dispose(); } catch { }
                Log("3D control disposed");
            }
            base.Dispose(disposing);
        }
    }
}
