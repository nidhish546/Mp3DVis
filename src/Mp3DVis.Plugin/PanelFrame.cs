using System;
using System.Drawing;
using System.Windows.Forms;

namespace Mp3DVis.Plugin
{
    /// <summary>
    /// A lightweight movable / resizable frame that lives INSIDE a Mission Planner container
    /// (the Flight Data map area), in the same way Mission Planner itself overlays its mini
    /// gimbal-video panel on the map. Title bar = drag handle; 5 px border + corner grip =
    /// resize. WebView2 is a child HWND that swallows mouse input, so all move/resize input
    /// is taken on the frame's own border/title and held with mouse capture.
    /// </summary>
    internal sealed class PanelFrame : UserControl
    {
        public const int BorderPx = 5;
        public const int TitlePx = 22;
        public static readonly Size MinSizePx = new Size(240, 170);

        private static readonly Color TitleBack = Color.FromArgb(34, 39, 46);
        private static readonly Color BorderBack = Color.FromArgb(58, 66, 78);
        private static readonly Color TitleFore = Color.FromArgb(214, 222, 232);

        private readonly Panel _title = new Panel { Dock = DockStyle.Top, Height = TitlePx, BackColor = TitleBack };
        private readonly Label _caption = new Label
        {
            AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = TitleFore, BackColor = TitleBack, Padding = new Padding(6, 0, 0, 0),
            Font = new Font("Segoe UI", 8.25f, FontStyle.Bold), Text = "3D Flight View",
        };
        private readonly Label _linkBadge = new Label
        {
            AutoSize = false, Dock = DockStyle.Right, Width = 92, TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(150, 160, 175), BackColor = TitleBack,
            Font = new Font("Segoe UI", 7.5f), Text = "NO VEHICLE",
        };
        public readonly Panel Content = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(16, 21, 27) };

        public readonly ContextMenuStrip Menu = new ContextMenuStrip();
        private readonly Label _btnMenu, _btnPop, _btnMax, _btnHide;

        private enum Drag { None, Move, N, S, E, W, NE, NW, SE, SW }
        private Drag _drag = Drag.None;
        private Point _dragStartScreen;
        private Rectangle _dragStartBounds;

        /// <summary>Raised on the UI thread after the user finishes moving or resizing.</summary>
        public event Action LayoutCommitted;
        public event Action PopOutClicked;
        public event Action MaximizeClicked;
        public event Action HideClicked;

        public bool AllowMoveResize { get; set; } = true;

        public PanelFrame()
        {
            DoubleBuffered = true;
            BackColor = BorderBack;
            Padding = new Padding(BorderPx, BorderPx, BorderPx, BorderPx);
            MinimumSize = MinSizePx;

            _btnHide = TitleButton("✕", "Hide 3D view (restore from the map right-click menu)");
            _btnMax = TitleButton("□", "Fill the map area / restore");
            _btnPop = TitleButton("⧉", "Pop out into its own window / dock back");
            _btnMenu = TitleButton("≡", "3D view options");

            // Actions fire on MouseUp inside the button rather than on Click: with a WebView2
            // (a separate browser process window) holding keyboard focus, WinForms' focus-driven
            // Button.Click is not reliable, while MouseUp always arrives.
            OnPress(_btnHide, () => HideClicked?.Invoke());
            OnPress(_btnMax, () => MaximizeClicked?.Invoke());
            OnPress(_btnPop, () => PopOutClicked?.Invoke());
            OnPress(_btnMenu, () => Menu.Show(_btnMenu, new Point(0, _btnMenu.Height)));

            _title.Controls.Add(_caption);
            _title.Controls.Add(_linkBadge);
            _title.Controls.Add(_btnMenu);
            _title.Controls.Add(_btnPop);
            _title.Controls.Add(_btnMax);
            _title.Controls.Add(_btnHide);
            Controls.Add(Content);
            Controls.Add(_title);

            foreach (Control c in new Control[] { _title, _caption, _linkBadge })
            {
                c.MouseDown += TitleMouseDown;
                c.MouseMove += (s, e) => OnDragMove();
                c.MouseUp += (s, e) => EndDrag();
                c.MouseCaptureChanged += (s, e) => { if (_drag != Drag.None && !((Control)s).Capture) EndDrag(); };
                c.ContextMenuStrip = Menu;
            }
        }

        private static readonly ToolTip Tips = new ToolTip();

        /// <summary>Title-bar glyph button. A Label (not a Button) so Mission Planner's theme
        /// manager leaves it alone and it never takes focus away from the 3D view.</summary>
        private Label TitleButton(string glyph, string tip)
        {
            var b = new Label
            {
                Text = glyph, Dock = DockStyle.Right, Width = 26, AutoSize = false,
                TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand,
                ForeColor = TitleFore, BackColor = TitleBack,
                Font = new Font("Segoe UI Symbol", 9f), Margin = Padding.Empty, Padding = Padding.Empty,
            };
            b.MouseEnter += (s, e) => b.BackColor = Color.FromArgb(64, 76, 92);
            b.MouseLeave += (s, e) => b.BackColor = TitleBack;
            Tips.SetToolTip(b, tip);
            return b;
        }

        private static void OnPress(Label b, Action a)
        {
            b.MouseUp += (s, e) =>
            {
                if (e.Button == MouseButtons.Left && b.ClientRectangle.Contains(e.Location))
                {
                    try { a(); } catch (Exception ex) { PluginLog.Error("title button action failed", ex); }
                }
            };
        }

        public string Caption { get => _caption.Text; set => _caption.Text = value; }

        public void SetLinkBadge(string text, Color color)
        {
            if (_linkBadge.Text == text && _linkBadge.ForeColor == color) return;
            _linkBadge.Text = text;
            _linkBadge.ForeColor = color;
        }

        public void SetWindowedLook(bool windowed)
        {
            // In its own window the OS frame does move/resize; hide our own chrome.
            _title.Visible = !windowed;
            Padding = windowed ? Padding.Empty : new Padding(BorderPx);
            AllowMoveResize = !windowed;
            _btnPop.Text = windowed ? "⇲" : "⧉";
        }

        public void SetMaximizedLook(bool max) => _btnMax.Text = max ? "❐" : "□";

        // ---------------------------------------------------------------- move

        private void TitleMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (e.Clicks >= 2) { MaximizeClicked?.Invoke(); return; }   // double-click title
            if (!AllowMoveResize || Dock != DockStyle.None) return;
            BeginDrag(Drag.Move, (Control)sender);
        }

        // ---------------------------------------------------------------- resize (border)

        private Drag HitTest(Point p)
        {
            if (!AllowMoveResize || Dock != DockStyle.None) return Drag.None;
            const int g = BorderPx + 3;
            bool l = p.X < g, r = p.X >= Width - g, t = p.Y < g, b = p.Y >= Height - g;
            if (t && l) return Drag.NW; if (t && r) return Drag.NE;
            if (b && l) return Drag.SW; if (b && r) return Drag.SE;
            if (l) return Drag.W; if (r) return Drag.E;
            if (t) return Drag.N; if (b) return Drag.S;
            return Drag.None;
        }

        private static Cursor CursorFor(Drag d)
        {
            switch (d)
            {
                case Drag.N: case Drag.S: return Cursors.SizeNS;
                case Drag.E: case Drag.W: return Cursors.SizeWE;
                case Drag.NE: case Drag.SW: return Cursors.SizeNESW;
                case Drag.NW: case Drag.SE: return Cursors.SizeNWSE;
                case Drag.Move: return Cursors.SizeAll;
                default: return Cursors.Default;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            var d = HitTest(e.Location);
            if (d != Drag.None) BeginDrag(d, this);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_drag != Drag.None) { OnDragMove(); return; }
            Cursor = CursorFor(HitTest(e.Location));
        }

        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); EndDrag(); }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_drag == Drag.None) Cursor = Cursors.Default;
        }

        private void BeginDrag(Drag d, Control captureOn)
        {
            _drag = d;
            _dragStartScreen = Control.MousePosition;
            _dragStartBounds = Bounds;
            captureOn.Capture = true;
            BringToFront();
        }

        private void OnDragMove()
        {
            if (_drag == Drag.None || Parent == null) return;
            var p = Control.MousePosition;
            int dx = p.X - _dragStartScreen.X, dy = p.Y - _dragStartScreen.Y;
            var r = _dragStartBounds;
            int minW = MinSizePx.Width, minH = MinSizePx.Height;

            switch (_drag)
            {
                case Drag.Move: r.X += dx; r.Y += dy; break;
                case Drag.E: r.Width = Math.Max(minW, r.Width + dx); break;
                case Drag.S: r.Height = Math.Max(minH, r.Height + dy); break;
                case Drag.SE: r.Width = Math.Max(minW, r.Width + dx); r.Height = Math.Max(minH, r.Height + dy); break;
                case Drag.W: { int w = Math.Max(minW, r.Width - dx); r.X = r.Right - w; r.Width = w; } break;
                case Drag.N: { int h = Math.Max(minH, r.Height - dy); r.Y = r.Bottom - h; r.Height = h; } break;
                case Drag.NW:
                    { int w = Math.Max(minW, r.Width - dx); r.X = r.Right - w; r.Width = w; }
                    { int h = Math.Max(minH, r.Height - dy); r.Y = r.Bottom - h; r.Height = h; }
                    break;
                case Drag.NE:
                    r.Width = Math.Max(minW, r.Width + dx);
                    { int h = Math.Max(minH, r.Height - dy); r.Y = r.Bottom - h; r.Height = h; }
                    break;
                case Drag.SW:
                    { int w = Math.Max(minW, r.Width - dx); r.X = r.Right - w; r.Width = w; }
                    r.Height = Math.Max(minH, r.Height + dy);
                    break;
            }
            Bounds = ClampToParent(r, Parent.ClientSize);
        }

        private void EndDrag()
        {
            if (_drag == Drag.None) return;
            _drag = Drag.None;
            Capture = false;
            Cursor = Cursors.Default;
            LayoutCommitted?.Invoke();
        }

        /// <summary>Keep the frame fully inside its container (and never larger than it).</summary>
        public static Rectangle ClampToParent(Rectangle r, Size parent)
        {
            if (parent.Width < 50 || parent.Height < 50) return r;
            r.Width = Math.Min(r.Width, parent.Width);
            r.Height = Math.Min(r.Height, parent.Height);
            r.X = Math.Max(0, Math.Min(r.X, parent.Width - r.Width));
            r.Y = Math.Max(0, Math.Min(r.Y, parent.Height - r.Height));
            return r;
        }
    }
}
