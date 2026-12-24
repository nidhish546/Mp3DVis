using System;
using System.Globalization;
using System.Text;

namespace Mp3DVis.Core
{
    /// <summary>
    /// Visual flight phase of the quadplane. Derived by <see cref="FlightStateClassifier"/>
    /// from EXTENDED_SYS_STATE (when the autopilot streams it), the real lift-motor /
    /// pusher servo outputs, flight mode and kinematics - never from a scripted timeline.
    /// </summary>
    public enum FlightPhase
    {
        Unknown,
        Disarmed,        // not armed
        Armed,           // armed, still on the ground
        VtolTakeoff,     // multicopter, climbing away from the ground
        VtolFlight,      // multicopter / hover in the air
        TransitionToFw,  // lift rotors still working, pusher accelerating
        FixedWing,       // wing-borne, lift rotors stopped/feathered
        TransitionToMc,  // back-transition: VTOL mode while still carrying speed
        VtolLanding,     // multicopter, descending to land
        Landed,          // back on the ground after a flight (still armed)
    }

    /// <summary>MAV_VTOL_STATE.</summary>
    public enum VtolState { Undefined = 0, TransitionToFw = 1, TransitionToMc = 2, Mc = 3, Fw = 4 }

    /// <summary>MAV_LANDED_STATE.</summary>
    public enum LandedState { Undefined = 0, OnGround = 1, InAir = 2, Takeoff = 3, Landing = 4 }

    /// <summary>
    /// One propulsion output as Mission Planner decoded it from SERVO_OUTPUT_RAW.
    /// Output is the PWM normalised to 0..1 with the autopilot's own limits
    /// (Q_M_PWM_MIN/MAX for lift motors, SERVOn_MIN/MAX for the throttle channel).
    /// It is a command level, NOT a measured RPM - the renderer turns it into a
    /// visualised rotor speed and says so.
    /// </summary>
    public sealed class MotorOutput
    {
        public int Number;       // ArduPilot motor number (Motor1 = SERVOn_FUNCTION 33), 0 for the pusher
        public int Channel;      // SERVOn output channel carrying it
        public int Pwm;          // microseconds
        public double Output;    // 0..1
    }

    /// <summary>Where a derived value came from - reported to the UI so heuristics are never mistaken for telemetry.</summary>
    public enum StateSource { None, Telemetry, ServoOutputs, Inferred, Synthetic }

    /// <summary>
    /// One timestamped sample of everything the renderer needs.
    /// Pure data, no MAVLink types, no UI types.
    ///
    /// ALTITUDE SEMANTICS (these used to be conflated - see README-INTEGRATION.md):
    ///   AltitudeMsl       metres above mean sea level (GLOBAL_POSITION_INT.alt, Mission Planner cs.altasl)
    ///   AltitudeRelative  metres above HOME           (GLOBAL_POSITION_INT.relative_alt, Mission Planner cs.alt)
    ///   AltitudeAgl       metres above terrain        (TERRAIN_REPORT.current_height, NaN if unknown)
    /// None of these is an ellipsoidal height. The renderer converts to Cesium's ellipsoid
    /// height itself (ground height at home + relative altitude by default), because only
    /// the renderer knows what ground surface it is drawing.
    /// </summary>
    public sealed class VehicleState
    {
        public long TimestampMs;
        public int Sequence;

        // position
        public double Latitude;          // degrees
        public double Longitude;         // degrees
        public bool HasPosition;         // false on a bench FC with no GPS fix
        public double AltitudeMsl;       // metres AMSL
        public double AltitudeRelative;  // metres above home
        public double AltitudeAgl = double.NaN;

        // attitude, radians, MAVLink body-NED convention
        public double Yaw;               // 0 = North, + clockwise from above
        public double Pitch;             // + = nose up
        public double Roll;              // + = right wing down
        public double YawRate, PitchRate, RollRate;

        // velocity / air data, m/s
        public double Airspeed, GroundSpeed, ClimbRate;

        // state
        public string Mode = "UNKNOWN";
        public bool Armed;
        public FlightPhase Phase = FlightPhase.Unknown;
        public VtolState Vtol = VtolState.Undefined;
        public LandedState Landed = LandedState.Undefined;
        public StateSource VtolSource = StateSource.None;
        public StateSource LandedSource = StateSource.None;

        // actuator demand, 0..1 for throttles, -1..1 for surfaces
        public double LiftThrottle, PushThrottle;
        public StateSource ActuatorSource = StateSource.None;
        public double Aileron, Elevator, Rudder;

        /// <summary>Per-motor lift outputs (real SERVO_OUTPUT_RAW values), null if not mapped.</summary>
        public MotorOutput[] Motors;
        /// <summary>Forward-thrust (pusher) output, null if no throttle channel is mapped.</summary>
        public MotorOutput Pusher;

        /// <summary>Serialise to the wire format consumed by bridge.js (protocol v2).</summary>
        public string ToJson()
        {
            var sb = new StringBuilder(560);
            sb.Append("{\"type\":\"pose\",\"v\":2,\"seq\":").Append(Sequence)
              .Append(",\"t\":").Append(TimestampMs)
              .Append(",\"pos\":{\"lat\":").Append(Latitude.ToString("F7", CultureInfo.InvariantCulture))
              .Append(",\"lon\":").Append(Longitude.ToString("F7", CultureInfo.InvariantCulture))
              .Append(",\"fix\":").Append(HasPosition ? "true" : "false")
              .Append(",\"msl\":").Append(F(AltitudeMsl))
              .Append(",\"rel\":").Append(F(AltitudeRelative))
              .Append(",\"agl\":").Append(F(AltitudeAgl))
              .Append("},\"att\":{\"y\":").Append(F(Yaw))
              .Append(",\"p\":").Append(F(Pitch))
              .Append(",\"r\":").Append(F(Roll))
              .Append("},\"air\":{\"tas\":").Append(F(Airspeed))
              .Append(",\"gs\":").Append(F(GroundSpeed))
              .Append(",\"vs\":").Append(F(ClimbRate))
              .Append("},\"st\":{\"mode\":\"").Append(Escape(Mode))
              .Append("\",\"armed\":").Append(Armed ? "true" : "false")
              .Append(",\"phase\":\"").Append(PhaseWire(Phase))
              .Append("\",\"vtol\":\"").Append(VtolWire(Vtol))
              .Append("\",\"landed\":\"").Append(LandedWire(Landed))
              .Append("\",\"src\":\"").Append(SourceWire(VtolSource)).Append('/').Append(SourceWire(ActuatorSource))
              .Append("\"},\"act\":{\"lift\":").Append(F(LiftThrottle))
              .Append(",\"push\":").Append(F(PushThrottle))
              .Append(",\"ail\":").Append(F(Aileron))
              .Append(",\"elev\":").Append(F(Elevator))
              .Append(",\"rud\":").Append(F(Rudder))
              .Append('}');
            if (Motors != null && Motors.Length > 0)
            {
                sb.Append(",\"mot\":[");
                for (int i = 0; i < Motors.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendMotor(sb, Motors[i], true);
                }
                sb.Append(']');
            }
            if (Pusher != null) { sb.Append(",\"pp\":"); AppendMotor(sb, Pusher, false); }
            sb.Append('}');
            return sb.ToString();
        }

        private static void AppendMotor(StringBuilder sb, MotorOutput m, bool withNumber)
        {
            sb.Append('{');
            if (withNumber) sb.Append("\"n\":").Append(m.Number).Append(',');
            sb.Append("\"ch\":").Append(m.Channel)
              .Append(",\"pwm\":").Append(m.Pwm)
              .Append(",\"o\":").Append(F(m.Output)).Append('}');
        }

        /// <summary>True if the visual content differs enough from <paramref name="o"/> to be worth sending.</summary>
        public bool DiffersFrom(VehicleState o)
        {
            if (o == null) return true;
            return Math.Abs(Latitude - o.Latitude) > 1e-8 || Math.Abs(Longitude - o.Longitude) > 1e-8
                || Math.Abs(AltitudeRelative - o.AltitudeRelative) > 0.005
                || Math.Abs(Yaw - o.Yaw) > 1e-4 || Math.Abs(Pitch - o.Pitch) > 1e-4 || Math.Abs(Roll - o.Roll) > 1e-4
                || Math.Abs(LiftThrottle - o.LiftThrottle) > 0.01 || Math.Abs(PushThrottle - o.PushThrottle) > 0.01
                || Armed != o.Armed || Phase != o.Phase || Mode != o.Mode || HasPosition != o.HasPosition
                || MotorsDiffer(Motors, o.Motors) || MotorDiffers(Pusher, o.Pusher);
        }

        private static bool MotorDiffers(MotorOutput a, MotorOutput b)
        {
            if (a == null || b == null) return a != b;
            return a.Channel != b.Channel || Math.Abs(a.Pwm - b.Pwm) > 3;
        }

        private static bool MotorsDiffer(MotorOutput[] a, MotorOutput[] b)
        {
            if (a == null || b == null) return a != b;
            if (a.Length != b.Length) return true;
            for (int i = 0; i < a.Length; i++)
                if (a[i].Number != b[i].Number || MotorDiffers(a[i], b[i])) return true;
            return false;
        }

        internal static string F(double v)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return "null";
            return v.ToString("0.#####", CultureInfo.InvariantCulture);
        }

        internal static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 4);
            foreach (var c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append(' ');
                else sb.Append(c);
            }
            return sb.ToString();
        }

        public static string PhaseWire(FlightPhase p)
        {
            switch (p)
            {
                case FlightPhase.Disarmed: return "DISARMED";
                case FlightPhase.Armed: return "ARMED";
                case FlightPhase.VtolTakeoff: return "VTOL_TAKEOFF";
                case FlightPhase.VtolFlight: return "VTOL_FLIGHT";
                case FlightPhase.TransitionToFw: return "TRANSITION";
                case FlightPhase.FixedWing: return "FIXED_WING";
                case FlightPhase.TransitionToMc: return "TRANSITION_BACK";
                case FlightPhase.VtolLanding: return "VTOL_LANDING";
                case FlightPhase.Landed: return "LANDED";
                default: return "UNKNOWN";
            }
        }

        public static string VtolWire(VtolState v)
        {
            switch (v)
            {
                case VtolState.Mc: return "MC";
                case VtolState.Fw: return "FW";
                case VtolState.TransitionToFw: return "TRANS_FW";
                case VtolState.TransitionToMc: return "TRANS_MC";
                default: return "UNDEF";
            }
        }

        public static string LandedWire(LandedState l)
        {
            switch (l)
            {
                case LandedState.OnGround: return "ON_GROUND";
                case LandedState.InAir: return "IN_AIR";
                case LandedState.Takeoff: return "TAKEOFF";
                case LandedState.Landing: return "LANDING";
                default: return "UNDEF";
            }
        }

        static string SourceWire(StateSource s)
        {
            switch (s)
            {
                case StateSource.Telemetry: return "tlm";
                case StateSource.ServoOutputs: return "servo";
                case StateSource.Inferred: return "inferred";
                case StateSource.Synthetic: return "sim";
                default: return "none";
            }
        }
    }

    /// <summary>Protocol messages that are not poses.</summary>
    public static class BridgeMessages
    {
        /// <summary>Link status: separates "renderer running" from "vehicle telemetry available".</summary>
        public static string Link(bool connected, bool live, double ageSec, string transport)
        {
            return "{\"type\":\"link\",\"connected\":" + (connected ? "true" : "false") +
                   ",\"live\":" + (live ? "true" : "false") +
                   ",\"age\":" + VehicleState.F(ageSec) +
                   ",\"transport\":\"" + VehicleState.Escape(transport) + "\"}";
        }

        public static string Home(double lat, double lon, double msl) =>
            string.Format(CultureInfo.InvariantCulture,
                "{{\"type\":\"setHome\",\"lat\":{0:F7},\"lon\":{1:F7},\"msl\":{2:F2}}}", lat, lon, msl);

        /// <summary>Where to park the aircraft while no vehicle has been seen (last known position).</summary>
        public static string IdlePose(double lat, double lon, double yawRad) =>
            string.Format(CultureInfo.InvariantCulture,
                "{{\"type\":\"idlePose\",\"lat\":{0:F7},\"lon\":{1:F7},\"y\":{2:F4}}}", lat, lon, yawRad);

        /// <summary>Frame layout used to map ArduPilot motor numbers onto the model's rotors.</summary>
        public static string MotorLayout(MotorLayout l)
        {
            var sb = new StringBuilder(400);
            sb.Append("{\"type\":\"motorLayout\",\"frame\":\"").Append(VehicleState.Escape(l.ClassName + "/" + l.TypeName))
              .Append("\",\"cls\":").Append(l.FrameClass).Append(",\"typ\":").Append(l.FrameType)
              .Append(",\"src\":\"").Append(VehicleState.Escape(l.Source)).Append("\",\"motors\":[");
            for (int i = 0; i < l.Motors.Count; i++)
            {
                var m = l.Motors[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"n\":").Append(m.Number).Append(",\"test\":").Append(m.TestOrder)
                  .Append(",\"rot\":\"").Append(VehicleState.Escape(m.Rotation))
                  .Append("\",\"roll\":").Append(VehicleState.F(m.RollFactor))
                  .Append(",\"pitch\":").Append(VehicleState.F(m.PitchFactor)).Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static string Recenter() => "{\"type\":\"recenter\"}";

        public static string Camera(string mode) => "{\"type\":\"setCamera\",\"mode\":\"" + VehicleState.Escape(mode) + "\"}";
        public static string Visibility(string mode) => "{\"type\":\"setVisibility\",\"mode\":\"" + VehicleState.Escape(mode) + "\"}";
    }

    /// <summary>
    /// Anything that can produce vehicle state (Mission Planner, synthetic, ...).
    /// The renderer is written against this interface only.
    /// </summary>
    public interface ITelemetrySource : IDisposable
    {
        event Action<VehicleState> StateUpdated;
        bool IsConnected { get; }
        void Start();
        void Stop();
    }
}
