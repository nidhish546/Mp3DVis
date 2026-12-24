using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Mp3DVis.Core;
using MissionPlanner;

namespace Mp3DVis.Plugin
{
    /// <summary>
    /// THE ONLY CLASS THAT READS MISSION PLANNER VEHICLE STATE.
    ///
    /// READ-ONLY by design. It never opens a port or socket, never creates a MAVLinkInterface,
    /// never sends a MAVLink message (not even SET_MESSAGE_INTERVAL). It only reads what Mission
    /// Planner has already decoded into the ACTIVE vehicle's CurrentState
    /// (MainV2.comPort.MAV.cs), so it is indifferent to whether MP is connected over
    /// USB/serial, UDP, TCP, or is replaying a tlog.
    ///
    /// Units: CurrentState applies the user's display-unit multipliers (feet, mph, ...) to
    /// altitude and speed; they are divided back out here so everything downstream is SI.
    /// </summary>
    public sealed class MissionPlannerTelemetrySource : ITelemetrySource
    {
        private const double LinkTimeoutSec = 3.0;
        private const double D2R = Math.PI / 180.0;

        private readonly MissionPlanner.Plugin.PluginHost _host;
        private readonly FlightStateClassifier _classifier = new FlightStateClassifier();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private bool _running;
        private VehicleState _lastSent;
        private double _lastSentSec = -1;

        // servo output mapping (from SERVOn_FUNCTION parameters, read-only)
        private static readonly Func<CurrentState, float>[] ChOut = BuildChannelGetters();
        private int _paramCountSeen = -1;
        private double _paramCheckSec = -100;
        private readonly List<int> _liftChannels = new List<int>();
        // lift motors: ArduPilot motor number -> output channel (SERVOn_FUNCTION 33..40 = Motor1..8, 82..85 = Motor9..12)
        private readonly SortedDictionary<int, int> _motorChannel = new SortedDictionary<int, int>();
        private readonly Dictionary<int, double[]> _chanLimits = new Dictionary<int, double[]>();
        private int _throttleChannel = -1;
        private double _liftMin = 1000, _liftMax = 2000, _thrMin = 1100, _thrMax = 1900;
        private bool _thrReversed;
        private bool _qPwmFromParams;
        private int _frameClass = -1, _frameType = -1;
        private readonly Dictionary<int, bool> _motorActive = new Dictionary<int, bool>();
        private readonly Dictionary<int, double> _motorLogSec = new Dictionary<int, double>();
        private bool _waitingServoLogged;

        public event Action<VehicleState> StateUpdated;
        /// <summary>Raised (plugin thread) when the vehicle's frame layout is known or changes.</summary>
        public event Action<MotorLayout> MotorLayoutChanged;
        /// <summary>Folder holding Mission Planner's APMotorLayout.json (MP's own motor-test layout table).</summary>
        public string MissionPlannerDir { get; set; }
        public MotorLayout CurrentLayout { get; private set; }

        /// <summary>A transport is open in Mission Planner (or a tlog is being replayed).</summary>
        public bool IsConnected { get; private set; }
        /// <summary>Connected AND the active vehicle has sent a valid packet in the last 3 s.</summary>
        public bool IsLive { get; private set; }
        public double LinkAgeSec { get; private set; } = double.PositiveInfinity;
        public string Transport { get; private set; } = "";
        public string ServoMappingDescription { get; private set; } = "not mapped";

        public MissionPlannerTelemetrySource(MissionPlanner.Plugin.PluginHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void Start() { _running = true; }
        public void Stop() { _running = false; }
        public void Dispose() { Stop(); }

        /// <summary>
        /// Called from Plugin.Loop() on Mission Planner's plugin thread. Never blocks, never throws.
        /// Emits a state only when live AND something visual changed (or 1 s keep-alive).
        /// </summary>
        public void Poll()
        {
            if (!_running) return;
            double now = _clock.Elapsed.TotalSeconds;

            var com = _host.comPort;
            var mav = com?.MAV;
            var cs = mav?.cs;
            if (com == null || cs == null) { IsConnected = IsLive = false; return; }

            // ---- link liveness (read-only view of MP's own connection) ----
            bool open = false;
            bool replay = false;
            try
            {
                var bs = com.BaseStream;
                bool liveOpen = bs != null && bs.IsOpen;
                // Telemetry-log replay: MP 1.3.83 clears logreadmode on pause and at the end of the
                // log but keeps logplaybackfile loaded, so a loaded log (with no live link open)
                // still counts as an active replay source and its last frame is held.
                var logFile = com.logplaybackfile;
                replay = com.logreadmode || (logFile != null && !liveOpen);
                open = liveOpen || replay;
                Transport = replay ? (com.logreadmode || LogAtEnd(logFile) ? "tlog" : "tlog (paused)")
                                   : (bs != null ? bs.GetType().Name : "");
            }
            catch { }
            IsConnected = open;
            double age = double.PositiveInfinity;
            try
            {
                var last = mav.lastvalidpacket;
                if (last > DateTime.MinValue) age = (DateTime.UtcNow - last).TotalSeconds;
            }
            catch { }
            if (replay) age = 0;   // replay time is not wall-clock time (also while paused / finished)
            LinkAgeSec = age;
            IsLive = open && age < LinkTimeoutSec;
            if (!IsLive) { _classifier.Reset(); return; }

            // ---- read CurrentState ----
            float ma = CurrentState.multiplieralt; if (ma == 0 || float.IsNaN(ma)) ma = 1;
            float ms = CurrentState.multiplierspeed; if (ms == 0 || float.IsNaN(ms)) ms = 1;

            double lat = cs.lat, lng = cs.lng;
            bool hasPos = !(Math.Abs(lat) < 1e-6 && Math.Abs(lng) < 1e-6) && cs.gpsstatus >= 2;

            var s = new VehicleState
            {
                TimestampMs = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds,
                Latitude = lat,
                Longitude = lng,
                HasPosition = hasPos,
                AltitudeMsl = cs.altasl / ma,        // GLOBAL_POSITION_INT.alt (AMSL)
                AltitudeRelative = cs.alt / ma,      // GLOBAL_POSITION_INT.relative_alt (above home)
                AltitudeAgl = cs.terrainactive ? cs.ter_curalt / ma : double.NaN,

                // CurrentState attitude is in DEGREES; convert exactly once, here.
                Yaw = cs.yaw * D2R,
                Pitch = cs.pitch * D2R,
                Roll = cs.roll * D2R,

                Airspeed = cs.airspeed / ms,
                GroundSpeed = cs.groundspeed / ms,
                ClimbRate = cs.climbrate / ms,
                Mode = cs.mode ?? "UNKNOWN",
                Armed = cs.armed,
            };

            RefreshServoMapping(mav, now);
            var inp = new FlightStateInputs
            {
                Mode = s.Mode,
                Armed = s.Armed,
                VtolStateRaw = SafeByte(() => cs.vtol_state),
                LandedStateRaw = SafeByte(() => cs.landed_state),
                LiftOutput = LiftOutput(cs),
                PusherOutput = PusherOutput(cs),
                RelativeAlt = s.AltitudeRelative,
                ClimbRate = s.ClimbRate,
                Airspeed = s.Airspeed,
                GroundSpeed = s.GroundSpeed,
                NowSec = now,
            };
            _classifier.Apply(ref inp, s);
            FillMotorOutputs(cs, s, now);

            // Visual control-surface deflection from attitude (cosmetic only).
            s.Aileron = Clamp(-s.Roll / 0.44, -1, 1);
            s.Elevator = Clamp(s.Pitch / 0.26, -1, 1);

            if (s.DiffersFrom(_lastSent) || now - _lastSentSec > 1.0)
            {
                _lastSent = s;
                _lastSentSec = now;
                StateUpdated?.Invoke(s);
            }
        }

        public VehicleState LastState => _lastSent;

        /// <summary>True when a loaded telemetry log has been read to its end (finished, not paused).</summary>
        private static bool LogAtEnd(System.IO.BinaryReader logFile)
        {
            try
            {
                var st = logFile?.BaseStream;
                return st != null && st.Position >= st.Length;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ servo mapping

        private void RefreshServoMapping(MAVState mav, double now)
        {
            if (now - _paramCheckSec < 5) return;
            _paramCheckSec = now;
            try
            {
                var prm = mav.param;
                if (prm == null) return;
                int count = prm.Count;
                if (count == _paramCountSeen) return;
                _paramCountSeen = count;

                _liftChannels.Clear(); _motorChannel.Clear(); _chanLimits.Clear(); _throttleChannel = -1;
                for (int n = 1; n <= ChOut.Length; n++)
                {
                    var f = P(prm, "SERVO" + n + "_FUNCTION");
                    if (double.IsNaN(f)) continue;
                    int fn = (int)f;
                    int motor = fn >= 33 && fn <= 40 ? fn - 32 : (fn >= 82 && fn <= 85 ? fn - 73 : 0);
                    if (motor > 0)
                    {
                        _liftChannels.Add(n);
                        if (!_motorChannel.ContainsKey(motor)) _motorChannel[motor] = n;
                    }
                    else if ((fn == 70 || fn == 73 || fn == 74) && _throttleChannel < 0) _throttleChannel = n; // Throttle / ThrottleLeft / ThrottleRight
                    _chanLimits[n] = new[] { Or(P(prm, "SERVO" + n + "_MIN"), 1000), Or(P(prm, "SERVO" + n + "_MAX"), 2000) };
                }
                double qmin = P(prm, "Q_M_PWM_MIN"), qmax = P(prm, "Q_M_PWM_MAX");
                _qPwmFromParams = qmin > 0 && qmax > qmin;
                if (_liftChannels.Count > 0)
                {
                    int c0 = _liftChannels[0];
                    _liftMin = _qPwmFromParams ? qmin : Or(P(prm, "SERVO" + c0 + "_MIN"), 1000);
                    _liftMax = _qPwmFromParams ? qmax : Or(P(prm, "SERVO" + c0 + "_MAX"), 2000);
                }
                if (_throttleChannel > 0)
                {
                    _thrMin = Or(P(prm, "SERVO" + _throttleChannel + "_MIN"), 1100);
                    _thrMax = Or(P(prm, "SERVO" + _throttleChannel + "_MAX"), 1900);
                    _thrReversed = P(prm, "SERVO" + _throttleChannel + "_REVERSED") == 1;
                }
                RefreshLayout(prm);
                var pairs = new List<string>();
                foreach (var kv in _motorChannel) pairs.Add("Motor" + kv.Key + "=SERVO" + kv.Value);
                ServoMappingDescription = _liftChannels.Count > 0
                    ? "lift motors " + string.Join(" ", pairs) + " (" + _liftMin + "-" + _liftMax + "us" +
                      (_qPwmFromParams ? " Q_M_PWM" : " SERVOn_MIN/MAX") + "), pusher " +
                      (_throttleChannel > 0 ? "SERVO" + _throttleChannel + " (" + _thrMin + "-" + _thrMax + "us" + (_thrReversed ? ", reversed" : "") + ")" : "ch3percent")
                    : (count > 0 ? "no Motor1-8 SERVOn_FUNCTION found - using mode inference" : "parameters not downloaded yet");
                PluginLog.Info("servo mapping: " + ServoMappingDescription + " (" + count + " params)");
            }
            catch (Exception ex) { PluginLog.Throttled("servomap", "servo mapping unavailable: " + ex.Message, 60); }
        }

        private double LiftOutput(CurrentState cs)
        {
            if (_liftChannels.Count == 0) return double.NaN;
            double sum = 0; int k = 0;
            foreach (var ch in _liftChannels)
            {
                if (ch > ChOut.Length || ChOut[ch - 1] == null) continue;
                float pwm = ChOut[ch - 1](cs);
                if (pwm < 800) continue;   // no SERVO_OUTPUT_RAW yet (averaged only for the flight-state classifier)
                sum += Clamp((pwm - _liftMin) / Math.Max(1, _liftMax - _liftMin), 0, 1); k++;
            }
            return k == 0 ? double.NaN : sum / k;
        }

        private double PusherOutput(CurrentState cs)
        {
            if (_throttleChannel > 0 && _throttleChannel <= ChOut.Length && ChOut[_throttleChannel - 1] != null)
            {
                float pwm = ChOut[_throttleChannel - 1](cs);
                if (pwm >= 800)
                {
                    double f = (pwm - _thrMin) / Math.Max(1, _thrMax - _thrMin);
                    return Clamp(_thrReversed ? 1 - f : f, 0, 1);
                }
            }
            // Mission Planner's own throttle percentage (SERVO3-based). Keep ch3percent, not throttlepct.
            try { return Clamp(cs.ch3percent / 100.0, 0, 1); } catch { return double.NaN; }
        }

        /// <summary>
        /// Per-motor outputs from SERVO_OUTPUT_RAW (already decoded by Mission Planner into
        /// cs.chNout). Each lift motor keeps its own channel and value, so a Mission Planner motor
        /// test of one motor shows as exactly one active output.
        /// </summary>
        private void FillMotorOutputs(CurrentState cs, VehicleState s, double now)
        {
            if (_motorChannel.Count > 0)
            {
                var list = new List<MotorOutput>(_motorChannel.Count);
                bool any = false;
                foreach (var kv in _motorChannel)
                {
                    int ch = kv.Value;
                    if (ch > ChOut.Length || ChOut[ch - 1] == null) continue;
                    float pwm = ChOut[ch - 1](cs);
                    if (pwm < 800) continue;          // no SERVO_OUTPUT_RAW for this channel yet
                    any = true;
                    double lo = _liftMin, hi = _liftMax;
                    if (!_qPwmFromParams && _chanLimits.TryGetValue(ch, out var lim)) { lo = lim[0]; hi = lim[1]; }
                    var m = new MotorOutput
                    {
                        Number = kv.Key, Channel = ch, Pwm = (int)Math.Round(pwm),
                        Output = Clamp((pwm - lo) / Math.Max(1, hi - lo), 0, 1),
                    };
                    list.Add(m);
                    LogMotorChange(m, now);
                }
                if (any) s.Motors = list.ToArray();
                else if (!_waitingServoLogged)
                {
                    _waitingServoLogged = true;
                    PluginLog.Info("motor channels mapped but no SERVO_OUTPUT_RAW values yet (RC_CHANNELS stream rate 0?)");
                }
            }
            if (_throttleChannel > 0 && _throttleChannel <= ChOut.Length && ChOut[_throttleChannel - 1] != null)
            {
                float pwm = ChOut[_throttleChannel - 1](cs);
                if (pwm >= 800)
                {
                    double f = (pwm - _thrMin) / Math.Max(1, _thrMax - _thrMin);
                    s.Pusher = new MotorOutput { Number = 0, Channel = _throttleChannel, Pwm = (int)Math.Round(pwm), Output = Clamp(_thrReversed ? 1 - f : f, 0, 1) };
                    LogMotorChange(s.Pusher, now);
                }
            }
        }

        /// <summary>One log line when a motor starts/stops (hysteresis, max one per motor per 2 s).</summary>
        private void LogMotorChange(MotorOutput m, double now)
        {
            _motorActive.TryGetValue(m.Number, out bool was);
            bool on = was ? m.Output > 0.02 : m.Output > 0.04;
            if (on == was) return;
            _motorLogSec.TryGetValue(m.Number, out double last);
            if (now - last < 2.0 && last > 0) return;
            _motorActive[m.Number] = on;
            _motorLogSec[m.Number] = now;
            PluginLog.Info((m.Number == 0 ? "pusher" : "Motor" + m.Number) + " (SERVO" + m.Channel + ") " +
                           (on ? "running" : "stopped") + " " + m.Pwm + "us output " + m.Output.ToString("F2", CultureInfo.InvariantCulture));
        }

        /// <summary>Q_FRAME_CLASS/Q_FRAME_TYPE (quadplane) or FRAME_CLASS/FRAME_TYPE -> APMotorLayout.json entry.</summary>
        private void RefreshLayout(MAVLink.MAVLinkParamList prm)
        {
            double fc = P(prm, "Q_FRAME_CLASS"), ft = P(prm, "Q_FRAME_TYPE");
            if (double.IsNaN(fc)) { fc = P(prm, "FRAME_CLASS"); ft = P(prm, "FRAME_TYPE"); }
            if (double.IsNaN(fc)) return;
            int c = (int)fc, t = double.IsNaN(ft) ? 1 : (int)ft;
            if (c == _frameClass && t == _frameType && CurrentLayout != null) return;
            _frameClass = c; _frameType = t;

            MotorLayout layout = null;
            try
            {
                var dir = MissionPlannerDir ?? AppDomain.CurrentDomain.BaseDirectory;
                var path = System.IO.Path.Combine(dir, "APMotorLayout.json");
                if (System.IO.File.Exists(path))
                    layout = MotorLayout.FromApMotorLayoutJson(System.IO.File.ReadAllText(path), c, t, "APMotorLayout.json");
            }
            catch (Exception ex) { PluginLog.Warn("APMotorLayout.json not readable: " + ex.Message); }
            if (layout == null)
            {
                layout = MotorLayout.DefaultQuadX();
                PluginLog.Warn("frame class " + c + " type " + t + " not found in APMotorLayout.json - using built-in QUAD/X");
            }
            CurrentLayout = layout;
            PluginLog.Info("motor layout: " + layout.Describe());
            try { MotorLayoutChanged?.Invoke(layout); } catch { }
        }

        private static Func<CurrentState, float>[] BuildChannelGetters()
        {
            var arr = new Func<CurrentState, float>[32];
            for (int n = 1; n <= 32; n++)
            {
                var pi = typeof(CurrentState).GetProperty("ch" + n + "out", BindingFlags.Public | BindingFlags.Instance);
                if (pi == null || pi.PropertyType != typeof(float)) continue;
                arr[n - 1] = (Func<CurrentState, float>)Delegate.CreateDelegate(typeof(Func<CurrentState, float>), pi.GetGetMethod());
            }
            return arr;
        }

        private static double P(MAVLink.MAVLinkParamList prm, string name)
        {
            try { return prm.ContainsKey(name) ? prm[name].Value : double.NaN; } catch { return double.NaN; }
        }

        private static double Or(double v, double d) => double.IsNaN(v) || v <= 0 ? d : v;
        private static int SafeByte(Func<byte> f) { try { return f(); } catch { return 0; } }
        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
