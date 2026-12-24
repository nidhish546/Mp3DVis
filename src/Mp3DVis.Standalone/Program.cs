using System;
using System.IO;
using System.Windows.Forms;
using Mp3DVis.Core;
using Mp3DVis.Render.Web;

namespace Mp3DVis.Standalone
{
    /// <summary>
    /// Development harness. Runs the ENTIRE 3D view with no Mission Planner
    /// installed, driven by a synthetic quadplane sortie.
    ///
    /// This is where you do Phase 1 and the attitude calibration. Do not open
    /// Mission Planner until the aircraft sits on the ground correctly and
    /// heading/pitch/roll are verified here - debugging inside MP's process is
    /// dramatically slower.
    /// </summary>
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    public class MainForm : Form
    {
        private readonly Mp3DVisControl _view = new Mp3DVisControl { Dock = DockStyle.Fill };
        private readonly SyntheticQuadplaneSource _source = new SyntheticQuadplaneSource();
        private readonly Timer _timer = new Timer { Interval = 20 };   // 50 Hz

        public MainForm()
        {
            Text = "Mp3DVis - standalone harness";
            Width = 1360; Height = 860;
            StartPosition = FormStartPosition.CenterScreen;

            var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
            foreach (var m in new[] { "chase", "cockpit", "orbit", "tower", "free" })
            {
                var mode = m;
                var b = new ToolStripButton(mode);
                b.Click += (s, e) => _view.SetCameraMode(mode);
                bar.Items.Add(b);
            }
            bar.Items.Add(new ToolStripSeparator());
            var vlos = new ToolStripButton("VLOS / BVLOS");
            bool bv = false;
            vlos.Click += (s, e) => { bv = !bv; _view.SetVisibilityMode(bv ? "bvlos" : "vlos"); };
            bar.Items.Add(vlos);
            var dev = new ToolStripButton("DevTools");
            dev.Click += (s, e) => _view.OpenDevTools();
            bar.Items.Add(dev);

            Controls.Add(_view);
            Controls.Add(bar);

            _source.StateUpdated += s => _view.PushState(s);

            Load += async (s, e) =>
            {
                var root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "web");
                await _view.InitialiseAsync(root);
                _source.Start();
                int n = 0;
                _timer.Tick += (a, b2) =>
                {
                    _source.Poll();
                    if (++n % 25 == 0) _view.SetLink(true, true, 0, "synthetic");
                };
                _timer.Start();
                _view.SetHome(12.97160, 77.59460, 900.0);
                _view.SetLink(true, true, 0, "synthetic");
            };
        }
    }
}
