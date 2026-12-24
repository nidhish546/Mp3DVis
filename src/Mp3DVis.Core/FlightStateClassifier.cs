using System;

namespace Mp3DVis.Core
{
    /// <summary>Raw inputs, already in SI units. NaN = not available.</summary>
    public struct FlightStateInputs
    {
        public string Mode;              // Mission Planner mode string, e.g. "QHOVER", "AUTO", "FBWA"
        public bool Armed;
        public int VtolStateRaw;         // EXTENDED_SYS_STATE.vtol_state, 0 = not received
        public int LandedStateRaw;       // EXTENDED_SYS_STATE.landed_state, 0 = not received
        public double LiftOutput;        // 0..1 mean lift-motor output from SERVO_OUTPUT_RAW, NaN if unmapped
        public double PusherOutput;      // 0..1 forward-throttle output, NaN if unknown
        public double RelativeAlt;       // m above home
        public double ClimbRate;         // m/s, + up
        public double Airspeed;          // m/s (or ground speed if no airspeed sensor)
        public double GroundSpeed;       // m/s
        public double NowSec;            // monotonic seconds
    }

    /// <summary>
    /// Derives the quadplane's visual flight state.
    ///
    /// Source priority (reported via VehicleState.*Source so the UI never presents a guess as fact):
    ///   1. EXTENDED_SYS_STATE vtol_state / landed_state - authoritative, but ArduPlane does not
    ///      stream it by default and this plugin never sends commands to request it.
    ///   2. Real lift-motor and pusher outputs (SERVO_OUTPUT_RAW mapped through SERVOn_FUNCTION) -
    ///      streamed by default, and correct even in AUTO VTOL takeoff/landing where the flight
    ///      mode alone says nothing about which propulsion is active.
    ///   3. Flight mode + kinematics - last resort.
    /// </summary>
    public sealed class FlightStateClassifier
    {
        public const double LiftOnThreshold = 0.12;
        public const double PushOnThreshold = 0.15;
        public const double BackTransitionSpeed = 9.0;

        private bool _wasAirborne;
        private double _lastAirborneSec = double.NegativeInfinity;
        private double _lastGroundSec = double.NegativeInfinity;

        public static bool IsQMode(string mode)
        {
            if (string.IsNullOrEmpty(mode)) return false;
            var m = mode.ToUpperInvariant();
            return m.StartsWith("Q") || m == "VTOL" || m.StartsWith("GUIDED_Q");
        }

        public void Reset() { _wasAirborne = false; _lastAirborneSec = _lastGroundSec = double.NegativeInfinity; }

        public void Apply(ref FlightStateInputs i, VehicleState s)
        {
            bool q = IsQMode(i.Mode);
            string mode = (i.Mode ?? "").ToUpperInvariant();
            bool haveLift = !double.IsNaN(i.LiftOutput);
            double lift = haveLift ? Clamp01(i.LiftOutput) : 0;
            double push = double.IsNaN(i.PusherOutput) ? 0 : Clamp01(i.PusherOutput);
            bool liftOn = haveLift && lift > LiftOnThreshold;
            bool pushOn = push > PushOnThreshold;
            double speed = i.Airspeed > 0.5 ? i.Airspeed : i.GroundSpeed;

            // ---------------- landed state ----------------
            if (i.LandedStateRaw >= 1 && i.LandedStateRaw <= 4)
            {
                s.Landed = (LandedState)i.LandedStateRaw;
                s.LandedSource = StateSource.Telemetry;
            }
            else
            {
                s.LandedSource = StateSource.Inferred;
                bool still = Math.Abs(i.RelativeAlt) < 1.5 && Math.Abs(i.ClimbRate) < 0.6 && i.GroundSpeed < 1.5;
                if (!i.Armed || still) s.Landed = LandedState.OnGround;
                else if (i.ClimbRate > 0.5 && i.RelativeAlt < 30 && (i.NowSec - _lastGroundSec) < 30) s.Landed = LandedState.Takeoff;
                else if (i.ClimbRate < -0.5 && (mode == "QLAND" || mode == "QRTL" || mode == "LAND" || (liftOn && !pushOn && i.RelativeAlt < 40)))
                    s.Landed = LandedState.Landing;
                else s.Landed = LandedState.InAir;
            }

            // ---------------- VTOL state ----------------
            if (i.VtolStateRaw >= 1 && i.VtolStateRaw <= 4)
            {
                s.Vtol = (VtolState)i.VtolStateRaw;
                s.VtolSource = StateSource.Telemetry;
            }
            else if (haveLift)
            {
                s.VtolSource = StateSource.ServoOutputs;
                if (liftOn && pushOn && !q) s.Vtol = VtolState.TransitionToFw;          // FW mode, rotors still assisting
                else if (liftOn && speed > BackTransitionSpeed && s.Landed != LandedState.OnGround) s.Vtol = VtolState.TransitionToMc;
                else if (liftOn || q || s.Landed == LandedState.OnGround && !pushOn) s.Vtol = VtolState.Mc;
                else s.Vtol = VtolState.Fw;
            }
            else
            {
                s.VtolSource = StateSource.Inferred;
                if (q) s.Vtol = (speed > BackTransitionSpeed && s.Landed == LandedState.InAir) ? VtolState.TransitionToMc : VtolState.Mc;
                else if (s.Landed == LandedState.OnGround) s.Vtol = VtolState.Mc;
                else s.Vtol = VtolState.Fw;
            }

            // ---------------- actuators for the animation ----------------
            if (haveLift)
            {
                s.LiftThrottle = lift;
                s.PushThrottle = push;
                s.ActuatorSource = StateSource.ServoOutputs;
            }
            else
            {
                s.ActuatorSource = StateSource.Inferred;
                bool mcLike = s.Vtol == VtolState.Mc || s.Vtol == VtolState.TransitionToFw || s.Vtol == VtolState.TransitionToMc;
                s.LiftThrottle = !i.Armed ? 0 : (s.Landed == LandedState.OnGround ? 0.08 : (mcLike ? 0.7 : 0));
                if (s.Vtol == VtolState.TransitionToFw) s.LiftThrottle = 0.45;
                s.PushThrottle = i.Armed ? push : 0;
            }

            // ---------------- phase ----------------
            bool air = s.Landed != LandedState.OnGround;
            if (air) { _wasAirborne = true; _lastAirborneSec = i.NowSec; }
            else _lastGroundSec = i.NowSec;

            if (!i.Armed)
            {
                s.Phase = FlightPhase.Disarmed;
                if (i.NowSec - _lastAirborneSec > 60) _wasAirborne = false;
            }
            else if (!air) s.Phase = _wasAirborne ? FlightPhase.Landed : FlightPhase.Armed;
            else
            {
                switch (s.Vtol)
                {
                    case VtolState.TransitionToFw: s.Phase = FlightPhase.TransitionToFw; break;
                    case VtolState.TransitionToMc: s.Phase = FlightPhase.TransitionToMc; break;
                    case VtolState.Fw: s.Phase = FlightPhase.FixedWing; break;
                    default:
                        s.Phase = s.Landed == LandedState.Takeoff ? FlightPhase.VtolTakeoff
                                : s.Landed == LandedState.Landing ? FlightPhase.VtolLanding
                                : FlightPhase.VtolFlight;
                        break;
                }
            }
        }

        static double Clamp01(double v) => v < 0 ? 0 : (v > 1 ? 1 : v);
    }
}
