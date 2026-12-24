using System;
using System.Drawing;
using System.Globalization;

namespace Mp3DVis.Plugin
{
    public enum PanelCorner { TopLeft, TopRight, BottomLeft, BottomRight }
    public enum PanelHostMode { Embedded, Window }

    /// <summary>
    /// Persistent panel layout, stored in Mission Planner's own config.xml through its
    /// Settings store (the same mechanism MP uses for FlightSplitter, HudSwap, window size...).
    ///
    /// Embedded position is stored relative to the NEAREST corner of the map area, so the
    /// panel stays glued to that corner when the Mission Planner window or its splitters are
    /// resized, instead of drifting or ending up off-screen.
    /// </summary>
    internal sealed class PanelLayout
    {
        private const string P = "Mp3DVis_";
        private readonly Func<string, string> _get;
        private readonly Action<string, string> _set;

        public bool Visible = true;
        public PanelHostMode Mode = PanelHostMode.Embedded;
        public bool Maximized;
        public PanelCorner Corner = PanelCorner.BottomRight;
        public int OffsetX = -1, OffsetY = -1;     // -1 = not yet placed -> use default
        public int Width = -1, Height = -1;
        public Rectangle WindowBounds = Rectangle.Empty;
        public string Camera = "chase";
        public string Visibility = "vlos";
        public double LastLat = double.NaN, LastLon = double.NaN, LastYawRad;
        public bool DebugSim;
        /// <summary>True while the default placement is in use (recomputed on every container resize, never persisted).</summary>
        public bool IsDefaultPlacement;

        public PanelLayout(Func<string, string> get, Action<string, string> set) { _get = get; _set = set; }

        public bool HasPlacement => OffsetX >= 0 && OffsetY >= 0 && Width > 0 && Height > 0;

        public void Load()
        {
            Visible = GetBool("Visible", true);
            Mode = Get("Mode") == "Window" ? PanelHostMode.Window : PanelHostMode.Embedded;
            Maximized = GetBool("Maximized", false);
            PanelCorner c; if (Enum.TryParse(Get("Corner") ?? "", out c)) Corner = c;
            OffsetX = GetInt("OffsetX", -1); OffsetY = GetInt("OffsetY", -1);
            Width = GetInt("Width", -1); Height = GetInt("Height", -1);
            int wx = GetInt("WinX", int.MinValue), wy = GetInt("WinY", int.MinValue), ww = GetInt("WinW", 0), wh = GetInt("WinH", 0);
            WindowBounds = (ww > 0 && wh > 0 && wx != int.MinValue) ? new Rectangle(wx, wy, ww, wh) : Rectangle.Empty;
            Camera = Get("Camera") ?? "chase";
            Visibility = Get("Visibility") ?? "vlos";
            LastLat = GetDouble("LastLat", double.NaN); LastLon = GetDouble("LastLon", double.NaN);
            LastYawRad = GetDouble("LastYaw", 0);
            DebugSim = GetBool("DebugSim", false);
        }

        public void Save()
        {
            Set("Visible", Visible ? "True" : "False");
            Set("Mode", Mode.ToString());
            Set("Maximized", Maximized ? "True" : "False");
            Set("Corner", Corner.ToString());
            if (!IsDefaultPlacement)
            {
                Set("OffsetX", I(OffsetX)); Set("OffsetY", I(OffsetY));
                Set("Width", I(Width)); Set("Height", I(Height));
            }
            if (!WindowBounds.IsEmpty)
            {
                Set("WinX", I(WindowBounds.X)); Set("WinY", I(WindowBounds.Y));
                Set("WinW", I(WindowBounds.Width)); Set("WinH", I(WindowBounds.Height));
            }
            Set("Camera", Camera);
            Set("Visibility", Visibility);
            if (!double.IsNaN(LastLat) && !double.IsNaN(LastLon))
            {
                Set("LastLat", LastLat.ToString("F7", CultureInfo.InvariantCulture));
                Set("LastLon", LastLon.ToString("F7", CultureInfo.InvariantCulture));
                Set("LastYaw", LastYawRad.ToString("F4", CultureInfo.InvariantCulture));
            }
            // DebugSim is only ever set by hand in config.xml; never written here.
        }

        public void ResetPlacement()
        {
            Mode = PanelHostMode.Embedded; Maximized = false; Visible = true;
            Corner = PanelCorner.BottomRight; OffsetX = OffsetY = Width = Height = -1;
            IsDefaultPlacement = false;
            foreach (var k in new[] { "OffsetX", "OffsetY", "Width", "Height" }) Set(k, "-1");
        }

        /// <summary>
        /// Default placement: bottom-right of the Flight Data map, left of Mission Planner's own
        /// zoom slider (the same slot MP uses for its mini gimbal-video overlay).
        /// </summary>
        public void ApplyDefault(Size container, int rightReserve)
        {
            Corner = PanelCorner.BottomRight;
            Width = Clamp((int)(container.Width * 0.40), 320, 760);
            Height = Clamp((int)(container.Height * 0.45), 240, 540);
            OffsetX = Math.Max(0, rightReserve) + 6;
            OffsetY = 34;   // clear of the map's bottom status strip
            IsDefaultPlacement = true;
        }

        /// <summary>Compute bounds inside the container from corner + offsets.</summary>
        public Rectangle BoundsIn(Size container)
        {
            int w = Math.Min(Width, container.Width), h = Math.Min(Height, container.Height);
            int x = (Corner == PanelCorner.TopLeft || Corner == PanelCorner.BottomLeft) ? OffsetX : container.Width - w - OffsetX;
            int y = (Corner == PanelCorner.TopLeft || Corner == PanelCorner.TopRight) ? OffsetY : container.Height - h - OffsetY;
            return PanelFrame.ClampToParent(new Rectangle(x, y, w, h), container);
        }

        /// <summary>Capture the user's placement, re-anchoring to the nearest container corner.</summary>
        public void Capture(Rectangle r, Size container)
        {
            IsDefaultPlacement = false;
            Width = r.Width; Height = r.Height;
            bool left = r.X + r.Width / 2 < container.Width / 2;
            bool top = r.Y + r.Height / 2 < container.Height / 2;
            Corner = top ? (left ? PanelCorner.TopLeft : PanelCorner.TopRight) : (left ? PanelCorner.BottomLeft : PanelCorner.BottomRight);
            OffsetX = Math.Max(0, left ? r.X : container.Width - r.Right);
            OffsetY = Math.Max(0, top ? r.Y : container.Height - r.Bottom);
        }

        private string Get(string k) { try { return _get(P + k); } catch { return null; } }
        private void Set(string k, string v) { try { _set(P + k, v); } catch { } }
        private bool GetBool(string k, bool d) { bool b; return bool.TryParse(Get(k), out b) ? b : d; }
        private int GetInt(string k, int d) { int i; return int.TryParse(Get(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out i) ? i : d; }
        private double GetDouble(string k, double d) { double v; return double.TryParse(Get(k), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : d; }
        private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
