using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Mp3DVis.Core;
using Mp3DVis.Render.Web;

namespace Mp3DVis.Plugin
{
    /// <summary>
    /// Mission Planner plugin entry point.
    ///
    /// Lifecycle (MissionPlanner 1.3.83 PluginLoader / MainV2.PluginThread):
    ///   Init()   - plugin thread-agnostic, before UI exists
    ///   Loaded() - UI thread, after Flight Data has been created -> build the panel
    ///   Loop()   - Mission Planner's plugin thread at loopratehz -> read telemetry
    ///   Exit()   - plugin thread during shutdown, while the UI thread pumps messages
    ///
    /// The 3D panel is created automatically at start-up, embedded in the Flight Data map area,
    /// and exists whether or not a vehicle is connected. Telemetry is consumed from Mission
    /// Planner's already-decoded CurrentState only - the plugin never opens a connection and
    /// never sends anything to the vehicle.
    /// </summary>
    public class Mp3DVisPlugin : MissionPlanner.Plugin.Plugin
    {
        public override string Name => "3D Flight View (Mp3DVis)";
        public override string Version => typeof(Mp3DVisPlugin).Assembly.GetName().Version.ToString();
        public override string Author => "Mp3DVis";

        private const string InstanceKey = "Mp3DVis.Plugin.Instance";

        private Mp3DVisControl _view;
        private PanelFrame _frame;
        private Control _container;
        private Form _window;
        private ToolStripMenuItem _mapMenuItem, _simMenuItem;
        private PanelLayout _layout;

        private MissionPlannerTelemetrySource _live;
        private SyntheticQuadplaneSource _sim;
        private volatile bool _useSim;
        private volatile bool _uiReady;

        private double _homeLat = double.NaN, _homeLon = double.NaN;
        private DateTime _lastLinkPush = DateTime.MinValue;
        private bool? _lastLive, _lastConnected;
        private volatile VehicleState _lastLiveState;

        // ================================================================== lifecycle

        public override bool Init()
        {
            // Never allow two instances in one process (e.g. a stray second copy of the DLL).
            if (AppDomain.CurrentDomain.GetData(InstanceKey) != null)
            {
                PluginLog.Warn("second Mp3DVis plugin instance ignored (" + Assembly.GetExecutingAssembly().Location + ")");
                return false;
            }
            AppDomain.CurrentDomain.SetData(InstanceKey, this);

            AssemblyResolver.Install();
            Mp3DVisControl.Log = s => PluginLog.Info("[view] " + s);
            loopratehz = 25;
            PluginLog.Info("plugin loaded: " + Assembly.GetExecutingAssembly().Location +
                           ", process " + (Environment.Is64BitProcess ? "x64" : "x86"));
            return true;
        }

        public override bool Loaded()
        {
            try
            {
                _live = new MissionPlannerTelemetrySource(Host) { MissionPlannerDir = Application.StartupPath };
                _live.StateUpdated += OnLiveState;
                _live.MotorLayoutChanged += l => _view?.SendCommand(BridgeMessages.MotorLayout(l), "motorLayout");
                _live.Start();
                PluginLog.Info("telemetry source attached (read-only view of MainV2.comPort.MAV.cs)");

                _sim = new SyntheticQuadplaneSource();
                _sim.StateUpdated += s => _view?.PushState(s);

                var main = Host.MainForm;
                if (main.InvokeRequired) main.BeginInvoke((Action)CreateUi);
                else CreateUi();
                return true;
            }
            catch (Exception ex)
            {
                PluginLog.Error("Loaded() failed", ex);
                return false;
            }
        }

        public override bool Loop()
        {
            if (!_uiReady) return true;
            try
            {
                if (_useSim) { _sim.Poll(); PushLink(true, true, 0, "synthetic"); return true; }

                _live.Poll();
                PushLink(_live.IsConnected, _live.IsLive, _live.LinkAgeSec, _live.Transport);

                if (_live.IsLive) UpdateHome();
            }
            catch (Exception ex) { PluginLog.Throttled("loop", "Loop error: " + ex.Message, 30); }
            return true;
        }

        public override bool Exit()
        {
            PluginLog.Info("plugin exit");
            try { _live?.Dispose(); } catch { }
            try { _sim?.Dispose(); } catch { }
            _uiReady = false;
            try
            {
                var main = Host.MainForm;
                if (main != null && main.IsHandleCreated && !main.IsDisposed)
                    main.BeginInvoke((Action)DisposeUi);
            }
            catch { }
            return true;
        }

        // ================================================================== telemetry

        private void OnLiveState(VehicleState s)
        {
            _lastLiveState = s;
            _view?.PushState(s);
        }

        private void PushLink(bool connected, bool live, double age, string transport)
        {
            var now = DateTime.UtcNow;
            bool changed = _lastLive != live || _lastConnected != connected;
            if (!changed && (now - _lastLinkPush).TotalMilliseconds < 500) return;
            _lastLinkPush = now;
            if (changed)
            {
                PluginLog.Info(live ? "telemetry available (" + transport + ")"
                             : connected ? "telemetry unavailable: link open but no packets for " + (double.IsInfinity(age) ? "-" : age.ToString("F1")) + " s"
                             : "no vehicle connected");
                _lastLive = live; _lastConnected = connected;
                if (!live) _homeLat = double.NaN;   // re-send home after reconnect
                UpdateBadge(connected, live);
            }
            _view?.SetLink(connected, live, double.IsInfinity(age) ? -1 : age, transport ?? "");
        }

        private void UpdateHome()
        {
            try
            {
                var h = Host.cs.HomeLocation;
                if (h == null || (Math.Abs(h.Lat) < 1e-6 && Math.Abs(h.Lng) < 1e-6)) return;
                if (!double.IsNaN(_homeLat) && Math.Abs(h.Lat - _homeLat) < 1e-7 && Math.Abs(h.Lng - _homeLon) < 1e-7) return;
                _homeLat = h.Lat; _homeLon = h.Lng;
                _view?.SetHome(h.Lat, h.Lng, h.Alt);
                PluginLog.Info("home " + h.Lat.ToString("F6") + "," + h.Lng.ToString("F6") + " alt " + h.Alt.ToString("F1"));
            }
            catch { }
        }

        private void UpdateBadge(bool connected, bool live)
        {
            var f = _frame;
            if (f == null || f.IsDisposed) return;
            string text = _useSim ? "SYNTHETIC" : live ? "● LIVE" : connected ? "LINK LOST" : "NO VEHICLE";
            Color col = _useSim ? Color.FromArgb(140, 200, 255) : live ? Color.FromArgb(110, 220, 130)
                      : connected ? Color.FromArgb(255, 170, 90) : Color.FromArgb(150, 160, 175);
            try { f.BeginInvoke((Action)(() => f.SetLinkBadge(text, col))); } catch { }
        }

        // ================================================================== UI

        private void CreateUi()
        {
            try
            {
                var settings = Host.config;
                _layout = new PanelLayout(k => settings[k], (k, v) => settings[k] = v);
                _layout.Load();

                var map = Host.FDGMapControl;
                _container = map?.Parent;
                if (_container == null) throw new InvalidOperationException("Flight Data map container not found");

                _view = new Mp3DVisControl { Dock = DockStyle.Fill };
                _view.PageReady += OnPageReady;
                _view.MessageFromPage += OnPageMessage;

                _frame = new PanelFrame { Visible = false };
                _frame.Content.Controls.Add(_view);
                BuildFrameMenu();
                _frame.LayoutCommitted += () => { _layout.Capture(_frame.Bounds, _container.ClientSize); _layout.Save(); };
                _frame.MaximizeClicked += ToggleMaximize;
                _frame.PopOutClicked += () => { if (_window == null) PopOut(); else DockBack(); };
                _frame.HideClicked += () => SetPanelVisible(false);

                _container.Controls.Add(_frame);
                _container.Resize += (s, e) => PlaceEmbedded();
                PluginLog.Info("3D panel created in " + _container.GetType().Name + " '" + _container.Name + "' (" + _container.ClientSize + ")");

                // Map right-click menu: the always-available way to bring a hidden panel back.
                try
                {
                    _mapMenuItem = new ToolStripMenuItem("3D Flight View") { CheckOnClick = true, Checked = _layout.Visible };
                    _mapMenuItem.Click += (s, e) => SetPanelVisible(_mapMenuItem.Checked);
                    Host.FDMenuMap.Items.Add(_mapMenuItem);
                }
                catch (Exception ex) { PluginLog.Warn("map menu item not added: " + ex.Message); }

                try { Host.MainForm.Closing += (s, e) => SaveOnClose(); } catch { }

                // Initial placement
                _frame.Visible = _layout.Visible && _layout.Mode == PanelHostMode.Embedded;
                PlaceEmbedded();
                _frame.BringToFront();
                if (_layout.Visible && _layout.Mode == PanelHostMode.Window) PopOut();

                // Start WebView2 once the control has a window handle (immediately if the panel is
                // visible; deferred until first shown if the user left it hidden).
                var webRoot = Path.Combine(ResourceDir, "web");
                Action init = async () => await _view.InitialiseAsync(webRoot);
                if (_view.IsHandleCreated) Host.MainForm.BeginInvoke(init);
                else
                {
                    EventHandler once = null;
                    once = (s, e) => { _view.HandleCreated -= once; Host.MainForm.BeginInvoke(init); };
                    _view.HandleCreated += once;
                }

                // Sticky page state
                if (!double.IsNaN(_layout.LastLat))
                    _view.SetIdlePose(_layout.LastLat, _layout.LastLon, _layout.LastYawRad);
                _view.SetCameraMode(_layout.Camera);
                _view.SetVisibilityMode(_layout.Visibility);
                _view.SetLink(false, false, -1, "");

                _uiReady = true;
                UpdateBadge(false, false);
            }
            catch (Exception ex)
            {
                PluginLog.Error("3D panel could not be created", ex);
            }
        }

        private void BuildFrameMenu()
        {
            var m = _frame.Menu;
            var cam = new ToolStripMenuItem("Camera");
            foreach (var pair in new[] {
                new[] { "chase", "Chase (follows heading; drag = orbit, wheel = zoom)" },
                new[] { "orbit", "Orbit (north-up follow)" },
                new[] { "free", "Free (release the aircraft)" },
                new[] { "cockpit", "Cockpit" },
                new[] { "tower", "Tower (from home)" } })
            {
                var md = pair[0];
                var item = new ToolStripMenuItem(pair[1]);
                item.Click += (s, e) => { _layout.Camera = md; _layout.Save(); _view.SetCameraMode(md); };
                cam.DropDownItems.Add(item);
            }
            cam.DropDownOpening += (s, e) =>
            {
                foreach (ToolStripItem it in cam.DropDownItems)
                    if (it is ToolStripMenuItem mi) mi.Checked = mi.Text.StartsWith(char.ToUpper(_layout.Camera[0]) + _layout.Camera.Substring(1), StringComparison.Ordinal);
            };
            m.Items.Add(cam);
            m.Items.Add("Re-center on aircraft", null, (s, e) => _view.SendCommand(BridgeMessages.Recenter()));

            var vis = new ToolStripMenuItem("Visibility");
            foreach (var pair in new[] { new[] { "vlos", "VLOS (clear)" }, new[] { "bvlos", "BVLOS (obscure beyond VLOS radius)" }, new[] { "auto", "Auto (obscure when aircraft is beyond VLOS radius)" } })
            {
                var md = pair[0];
                var item = new ToolStripMenuItem(pair[1]);
                item.Click += (s, e) => { _layout.Visibility = md; _layout.Save(); _view.SetVisibilityMode(md); };
                vis.DropDownItems.Add(item);
            }
            vis.DropDownOpening += (s, e) =>
            {
                for (int i = 0; i < vis.DropDownItems.Count; i++)
                    ((ToolStripMenuItem)vis.DropDownItems[i]).Checked = new[] { "vlos", "bvlos", "auto" }[i] == _layout.Visibility;
            };
            m.Items.Add(vis);
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Reset panel layout", null, (s, e) => ResetLayout());
            m.Items.Add("Open developer tools", null, (s, e) => _view.OpenDevTools());

            if (_layout.DebugSim)   // developer-only, enabled by Mp3DVis_DebugSim=True in config.xml
            {
                _simMenuItem = new ToolStripMenuItem("Synthetic flight (debug)") { CheckOnClick = true };
                _simMenuItem.Click += (s, e) =>
                {
                    _useSim = _simMenuItem.Checked;
                    if (_useSim) { _sim.Start(); _view.SetHome(12.97160, 77.59460, 900.0); } else { _sim.Stop(); _homeLat = double.NaN; }
                    _lastLive = null;
                    PluginLog.Info("debug synthetic flight " + (_useSim ? "ON" : "OFF"));
                };
                m.Items.Add(_simMenuItem);
            }
        }

        private int RightReserve()
        {
            try
            {
                var z = _container.Controls.Find("TRK_zoom", false).FirstOrDefault();
                if (z != null && z.Visible) return _container.ClientSize.Width - z.Left;
            }
            catch { }
            return 44;
        }

        private void PlaceEmbedded()
        {
            if (_frame == null || _container == null || _window != null) return;
            var size = _container.ClientSize;
            if (size.Width < 300 || size.Height < 200) return;   // container not laid out yet

            if (_layout.Maximized) { _frame.Dock = DockStyle.Fill; _frame.SetMaximizedLook(true); return; }
            _frame.Dock = DockStyle.None;
            _frame.SetMaximizedLook(false);
            if (!_layout.HasPlacement || _layout.IsDefaultPlacement)
            {
                // Default slot, re-derived from the current map size until the user moves or
                // resizes the panel (Mission Planner lays the map out in several passes at start-up).
                bool first = !_layout.HasPlacement;
                _layout.ApplyDefault(size, RightReserve());
                if (first) PluginLog.Info("default panel placement " + _layout.BoundsIn(size) + " in " + size);
            }
            _frame.Bounds = _layout.BoundsIn(size);
        }

        private void ToggleMaximize()
        {
            if (_window != null) return;
            _layout.Maximized = !_layout.Maximized;
            _layout.Save();
            PlaceEmbedded();
            _frame.BringToFront();
        }

        private void SetPanelVisible(bool visible)
        {
            _layout.Visible = visible;
            _layout.Save();
            if (_mapMenuItem != null) _mapMenuItem.Checked = visible;
            if (_window != null) { if (visible) _window.Show(); else _window.Hide(); }
            else
            {
                _frame.Visible = visible;
                if (visible) { PlaceEmbedded(); _frame.BringToFront(); }
            }
            PluginLog.Info("3D panel " + (visible ? "shown" : "hidden"));
        }

        private void PopOut()
        {
            if (_window != null) return;
            _window = new Form
            {
                Text = "3D Flight View",
                ShowInTaskbar = false,
                FormBorderStyle = FormBorderStyle.Sizable,
                StartPosition = FormStartPosition.Manual,
                BackColor = Color.FromArgb(16, 21, 27),
                MinimumSize = new Size(320, 240),
            };
            var wb = _layout.WindowBounds;
            if (wb.IsEmpty || !Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(wb)))
            {
                var at = _frame.Visible ? _frame.PointToScreen(Point.Empty) : Host.MainForm.PointToScreen(new Point(100, 100));
                wb = new Rectangle(at, new Size(Math.Max(640, _frame.Width), Math.Max(420, _frame.Height)));
            }
            _window.Bounds = wb;

            _frame.Content.Controls.Remove(_view);
            _window.Controls.Add(_view);
            _frame.Visible = false;

            _window.ResizeEnd += (s, e) => SaveWindowBounds();
            _window.Move += (s, e) => SaveWindowBounds();
            _window.FormClosing += (s, e) =>
            {
                if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; DockBack(); }
            };
            _layout.Mode = PanelHostMode.Window;
            _layout.Save();
            _window.Show(Host.MainForm);   // owned by Mission Planner: stays above it, minimises with it
            PluginLog.Info("3D panel popped out");
        }

        private void SaveWindowBounds()
        {
            if (_window == null || _window.WindowState != FormWindowState.Normal) return;
            _layout.WindowBounds = _window.Bounds;
            _layout.Save();
        }

        private void DockBack()
        {
            if (_window == null) return;
            SaveWindowBounds();
            _window.Controls.Remove(_view);
            _frame.Content.Controls.Add(_view);
            var w = _window; _window = null;
            try { w.Hide(); w.Dispose(); } catch { }
            _layout.Mode = PanelHostMode.Embedded;
            _layout.Visible = true;
            _layout.Save();
            _frame.Visible = true;
            PlaceEmbedded();
            _frame.BringToFront();
            PluginLog.Info("3D panel docked back");
        }

        private void ResetLayout()
        {
            if (_window != null) DockBack();
            _layout.ResetPlacement();
            _layout.Save();
            _frame.Visible = true;
            if (_mapMenuItem != null) _mapMenuItem.Checked = true;
            PlaceEmbedded();
            _frame.BringToFront();
        }

        private void SaveOnClose()
        {
            try
            {
                if (_layout == null) return;
                if (_window != null) { SaveWindowBounds(); _layout.Mode = PanelHostMode.Window; }
                var s = _lastLiveState;
                if (s != null && s.HasPosition)
                {
                    _layout.LastLat = s.Latitude; _layout.LastLon = s.Longitude; _layout.LastYawRad = s.Yaw;
                }
                _layout.Save();
                PluginLog.Info("layout saved on close");
            }
            catch (Exception ex) { PluginLog.Error("layout save failed", ex); }
        }

        private void DisposeUi()
        {
            try { if (_mapMenuItem != null) Host.FDMenuMap.Items.Remove(_mapMenuItem); } catch { }
            try { _window?.Dispose(); } catch { }
            try { _view?.Dispose(); } catch { }
            try { _frame?.Dispose(); } catch { }
            _view = null; _frame = null; _window = null;
            PluginLog.Info("3D panel disposed");
        }

        private void OnPageReady()
        {
            PluginLog.Info("3D page ready (Cesium + aircraft loaded)");
        }

        private void OnPageMessage(string msg)
        {
            if (msg.IndexOf("\"type\":\"cameraChanged\"", StringComparison.Ordinal) >= 0)
            {
                // camera buttons inside the 3D page: persist the choice like the menu does
                foreach (var md in new[] { "chase", "orbit", "free", "cockpit", "tower" })
                    if (msg.IndexOf("\"mode\":\"" + md + "\"", StringComparison.Ordinal) >= 0)
                    { _layout.Camera = md; try { _layout.Save(); } catch { } break; }
                return;
            }
            if (msg.IndexOf("\"type\":\"stats\"", StringComparison.Ordinal) >= 0)
                PluginLog.Throttled("stats", "renderer " + msg, 60);
            else if (msg.IndexOf("\"type\":\"ready\"", StringComparison.Ordinal) < 0)
                PluginLog.Info("page: " + (msg.Length > 400 ? msg.Substring(0, 400) : msg));
            else
                PluginLog.Info("page: " + msg);
        }

        /// <summary>
        /// Folder holding the plugin's private files. Deployed layout:
        ///   plugins\Mp3DVis.Plugin.dll          (entry point - MP only scans plugins\*.dll)
        ///   plugins\Mp3DVis\*.dll, runtimes\, web\
        /// Falls back to the entry assembly's own folder for a flat layout.
        /// </summary>
        internal static string ResourceDir
        {
            get
            {
                var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                var sub = Path.Combine(dir, "Mp3DVis");
                return File.Exists(Path.Combine(sub, "web", "index.html")) ? sub : dir;
            }
        }
    }

    /// <summary>Resolves plugin-private dependencies (Core, Render.Web, WebView2) from plugins\Mp3DVis\.</summary>
    internal static class AssemblyResolver
    {
        private static bool _installed;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            var dirs = new[] { Mp3DVisPlugin.ResourceDir, Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) };
            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                try
                {
                    var an = new AssemblyName(args.Name);
                    if (!an.Name.StartsWith("Mp3DVis.", StringComparison.OrdinalIgnoreCase) &&
                        !an.Name.StartsWith("Microsoft.Web.WebView2", StringComparison.OrdinalIgnoreCase))
                        return null;
                    var loaded = AppDomain.CurrentDomain.GetAssemblies()
                        .FirstOrDefault(a => string.Equals(a.GetName().Name, an.Name, StringComparison.OrdinalIgnoreCase));
                    if (loaded != null) return loaded;
                    foreach (var d in dirs)
                    {
                        var path = Path.Combine(d, an.Name + ".dll");
                        if (File.Exists(path)) return Assembly.LoadFrom(path);
                    }
                }
                catch { }
                return null;
            };
        }
    }
}
