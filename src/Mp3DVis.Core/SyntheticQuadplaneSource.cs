using System;

namespace Mp3DVis.Core
{
    /// <summary>
    /// Scripted quadplane sortie: arm, VTOL climb, transition to forward
    /// flight, banked circuit, transition back, VTOL descent, land. 120 s loop.
    ///
    /// Deterministic and dependency-free, so it runs in unit tests and in the
    /// standalone harness. This is what you build Phases 1-5 against.
    /// </summary>
    public sealed class SyntheticQuadplaneSource : ITelemetrySource
    {
        private const double HomeLat = 12.97160;
        private const double HomeLon = 77.59460;
        private const double HomeAlt = 900.0;
        private const double D2R = Math.PI / 180.0;

        private DateTime _t0;
        private bool _running;

        public event Action<VehicleState> StateUpdated;
        public bool IsConnected => _running;

        public void Start() { _t0 = DateTime.UtcNow; _running = true; }
        public void Stop() { _running = false; }
        public void Dispose() { Stop(); }

        /// <summary>Call at ~50 Hz.</summary>
        public void Poll()
        {
            if (!_running) return;
            var now = DateTime.UtcNow;
            double T = (now - _t0).TotalSeconds % 120.0;

            var s = new VehicleState
            {
                TimestampMs = (long)(now - new DateTime(1970, 1, 1)).TotalMilliseconds,
                Latitude = HomeLat,
                Longitude = HomeLon,
                Mode = "AUTO",
                Armed = T > 4,
                HasPosition = true,
                VtolSource = StateSource.Synthetic,
                LandedSource = StateSource.Synthetic,
                ActuatorSource = StateSource.Synthetic,
            };

            double alt;
            if (T < 5)
            {
                alt = 0; s.LiftThrottle = 0; s.PushThrottle = 0;
                s.Vtol = VtolState.Mc; s.Phase = T > 4 ? FlightPhase.Armed : FlightPhase.Disarmed;
                s.Landed = LandedState.OnGround;
            }
            else if (T < 20)
            {
                double f = (T - 5) / 15.0;
                alt = 60 * f; s.LiftThrottle = 0.85;
                s.Pitch = 3 * D2R; s.ClimbRate = 4.0;
                s.Vtol = VtolState.Mc; s.Phase = FlightPhase.VtolTakeoff;
                s.Landed = LandedState.Takeoff;
            }
            else if (T < 30)
            {
                double f = (T - 20) / 10.0;
                alt = 60 + 20 * f;
                s.LiftThrottle = 0.85 * (1 - f); s.PushThrottle = f;
                s.Pitch = 5 * D2R;
                s.Vtol = VtolState.TransitionToFw; s.Phase = FlightPhase.TransitionToFw;
                s.Landed = LandedState.InAir;
            }
            else if (T < 85)
            {
                double f = (T - 30) / 55.0;
                alt = 80 + 15 * Math.Sin(f * Math.PI * 2);
                s.LiftThrottle = 0; s.PushThrottle = 0.92;
                s.Vtol = VtolState.Fw; s.Phase = FlightPhase.FixedWing;
                s.Landed = LandedState.InAir;

                double turns = f * Math.PI * 4;
                s.Yaw = turns % (Math.PI * 2);
                s.Roll = 20 * D2R * Math.Cos(turns);
                s.Pitch = 2 * D2R + 4 * D2R * Math.Cos(f * Math.PI * 2);
                const double R = 0.0045;
                s.Latitude = HomeLat + R * Math.Cos(turns);
                s.Longitude = HomeLon + R * Math.Sin(turns) * 1.03;
                s.Airspeed = 21; s.GroundSpeed = 20;
            }
            else if (T < 97)
            {
                double f = (T - 85) / 12.0;
                alt = 95 - 35 * f;
                s.LiftThrottle = f; s.PushThrottle = 0.92 * (1 - f);
                s.Pitch = -3 * D2R; s.ClimbRate = -2.9;
                s.Vtol = VtolState.TransitionToMc; s.Phase = FlightPhase.TransitionToMc;
                s.Landed = LandedState.InAir;
                s.Latitude = HomeLat + 0.0045 * (1 - f);
            }
            else if (T < 116)
            {
                double f = (T - 97) / 19.0;
                alt = 60 * (1 - f);
                s.LiftThrottle = 0.72; s.ClimbRate = -3.2;
                s.Vtol = VtolState.Mc; s.Phase = FlightPhase.VtolLanding;
                s.Landed = LandedState.Landing;
            }
            else
            {
                alt = 0;
                s.Vtol = VtolState.Mc; s.Phase = FlightPhase.Landed;
                s.Landed = LandedState.OnGround;
            }

            s.AltitudeRelative = alt;
            s.AltitudeMsl = HomeAlt + alt;
            s.AltitudeAgl = alt;
            s.Aileron = Clamp(-s.Roll / 0.44, -1, 1);
            s.Elevator = Clamp(s.Pitch / 0.26, -1, 1);

            // SITL-style outputs: SERVO5..8 = Motor1..4, SERVO3 = throttle (pusher)
            double lift = s.Armed && s.Vtol != VtolState.Fw ? Math.Max(s.LiftThrottle, 0.08) : 0;
            s.Motors = new MotorOutput[4];
            for (int n = 1; n <= 4; n++)
                s.Motors[n - 1] = new MotorOutput { Number = n, Channel = n + 4, Pwm = (int)(1000 + 1000 * lift), Output = lift };
            s.Pusher = new MotorOutput { Number = 0, Channel = 3, Pwm = (int)(1100 + 800 * s.PushThrottle), Output = s.PushThrottle };

            StateUpdated?.Invoke(s);
        }

        private static double Clamp(double v, double lo, double hi) =>
            v < lo ? lo : (v > hi ? hi : v);
    }
}
