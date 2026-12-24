using System;
using Mp3DVis.Core;

int fails = 0;
void Check(string name, bool ok) { Console.WriteLine((ok ? "PASS " : "FAIL ") + name); if (!ok) fails++; }

VehicleState Run(FlightStateClassifier c, string mode, bool armed, double lift, double push, double rel, double climb, double speed, double t,
                 int vtolRaw = 0, int landedRaw = 0)
{
    var i = new FlightStateInputs { Mode = mode, Armed = armed, LiftOutput = lift, PusherOutput = push, RelativeAlt = rel,
        ClimbRate = climb, Airspeed = speed, GroundSpeed = speed, NowSec = t, VtolStateRaw = vtolRaw, LandedStateRaw = landedRaw };
    var s = new VehicleState(); c.Apply(ref i, s); return s;
}

var k = new FlightStateClassifier();
Check("disarmed", Run(k, "QSTABILIZE", false, 0, 0, 0, 0, 0, 0).Phase == FlightPhase.Disarmed);
Check("armed on ground", Run(k, "QLOITER", true, 0.05, 0, 0.1, 0, 0, 1).Phase == FlightPhase.Armed);
Check("vtol takeoff in AUTO (servo outputs)", Run(k, "AUTO", true, 0.7, 0, 5, 2.0, 0.5, 3).Phase == FlightPhase.VtolTakeoff);
Check("vtol hover", Run(k, "QLOITER", true, 0.55, 0, 40, 0, 1, 40).Phase == FlightPhase.VtolFlight);
Check("transition to FW", Run(k, "AUTO", true, 0.5, 0.8, 40, 0, 12, 50).Phase == FlightPhase.TransitionToFw);
Check("fixed wing", Run(k, "AUTO", true, 0.0, 0.7, 80, 0, 20, 60).Phase == FlightPhase.FixedWing);
var fw = Run(k, "AUTO", true, 0.0, 0.7, 80, 0, 20, 61);
Check("fixed wing feathered + lift 0", fw.Vtol == VtolState.Fw && fw.LiftThrottle == 0);
Check("transition back (VTOL mode, still fast)", Run(k, "QRTL", true, 0.6, 0.0, 60, -0.2, 14, 70).Phase == FlightPhase.TransitionToMc);
Check("vtol landing", Run(k, "QLAND", true, 0.5, 0, 20, -1.5, 0.5, 80).Phase == FlightPhase.VtolLanding);
Check("landed after flight", Run(k, "QLAND", true, 0.05, 0, 0.2, 0, 0, 90).Phase == FlightPhase.Landed);
Check("EXTENDED_SYS_STATE wins", Run(new FlightStateClassifier(), "FBWA", true, 0.0, 0.8, 50, 0, 20, 1, vtolRaw: 3, landedRaw: 2).Vtol == VtolState.Mc);
var inf = Run(new FlightStateClassifier(), "FBWA", true, double.NaN, 0.6, 50, 0, 20, 1);
Check("mode inference fallback FW", inf.Vtol == VtolState.Fw && inf.VtolSource == StateSource.Inferred);
var q = Run(new FlightStateClassifier(), "QHOVER", true, double.NaN, 0, 30, 0, 1, 1);
Check("mode inference fallback MC", q.Vtol == VtolState.Mc && q.LiftThrottle > 0.5);

var js = new VehicleState { Latitude = 12.5, Longitude = 77.5, AltitudeMsl = 912.3, AltitudeRelative = 12.3, Mode = "Q\"X", HasPosition = true }.ToJson();
Check("json v2 fields", js.Contains("\"v\":2") && js.Contains("\"msl\":912.3") && js.Contains("\"rel\":12.3") && js.Contains("\"agl\":null") && !js.Contains("\"hae\""));
Check("json escaping", js.Contains("Q\\\"X"));
Check("json invariant culture", !js.Contains(",5,"));
// ---- per-motor outputs on the wire ----
var mt = new VehicleState { Motors = new[] {
    new MotorOutput { Number = 1, Channel = 5, Pwm = 1150, Output = 0.15 },
    new MotorOutput { Number = 2, Channel = 6, Pwm = 1000, Output = 0 } },
    Pusher = new MotorOutput { Channel = 3, Pwm = 1100, Output = 0 } };
var mj = mt.ToJson();
Check("json motors array", mj.Contains("\"mot\":[{\"n\":1,\"ch\":5,\"pwm\":1150,\"o\":0.15},{\"n\":2,\"ch\":6,\"pwm\":1000,\"o\":0}]"));
Check("json pusher", mj.Contains("\"pp\":{\"ch\":3,\"pwm\":1100,\"o\":0}") && mj.EndsWith("}}"));
Check("json without motors has no mot/pp", !js.Contains("\"mot\"") && !js.Contains("\"pp\""));
var mt2 = new VehicleState { Motors = new[] {
    new MotorOutput { Number = 1, Channel = 5, Pwm = 1000, Output = 0 },
    new MotorOutput { Number = 2, Channel = 6, Pwm = 1000, Output = 0 } },
    Pusher = new MotorOutput { Channel = 3, Pwm = 1100, Output = 0 } };
Check("motor test start is a visual change", mt.DiffersFrom(mt2));

// ---- APMotorLayout.json parsing (format as shipped with Mission Planner) ----
var apj = "{\n\t\"Version\": \"AP_Motors library test ver 1.2\",\n\t\"layouts\": [\n\t\t{\n\t\t\t\"Class\": 1,\n\t\t\t\"ClassName\": \"QUAD\",\n\t\t\t\"Type\": 0,\n\t\t\t\"TypeName\": \"PLUS\",\n\t\t\t\"motors\": [\n\t\t\t\t{\n\t\t\t\t\t\"Number\": 1,\n\t\t\t\t\t\"TestOrder\": 2,\n\t\t\t\t\t\"Rotation\": \"CCW\",\n\t\t\t\t\t\"Roll\": -0.5000,\n\t\t\t\t\t\"Pitch\": -0.0000\n\t\t\t\t}\n\t\t\t]\n\t\t},\n\t\t{\"Class\": 1, \"ClassName\": \"QUAD\", \"Type\": 1, \"TypeName\": \"X\", \"motors\": [" +
  "{\"Number\": 1, \"TestOrder\": 1, \"Rotation\": \"CCW\", \"Roll\": -0.5000, \"Pitch\": 0.5000}," +
  "{\"Number\": 2, \"TestOrder\": 3, \"Rotation\": \"CCW\", \"Roll\": 0.5000, \"Pitch\": -0.5000}," +
  "{\"Number\": 3, \"TestOrder\": 4, \"Rotation\": \"CW\", \"Roll\": 0.5000, \"Pitch\": 0.5000}," +
  "{\"Number\": 4, \"TestOrder\": 2, \"Rotation\": \"CW\", \"Roll\": -0.5000, \"Pitch\": -0.5000}]}]}";
var lx = MotorLayout.FromApMotorLayoutJson(apj, 1, 1, "test");
Check("layout QUAD/X found", lx != null && lx.TypeName == "X" && lx.Motors.Count == 4);
Check("layout QUAD/X Motor1 = test A, front-right, CCW", lx.Motors[0].TestOrder == 1 && lx.Motors[0].RollFactor < 0 && lx.Motors[0].PitchFactor > 0 && lx.Motors[0].Rotation == "CCW");
Check("layout QUAD/X matches built-in default", lx.Describe().Replace("[test]", "") == MotorLayout.DefaultQuadX().Describe().Replace("[built-in]", ""));
Check("layout QUAD/PLUS found", MotorLayout.FromApMotorLayoutJson(apj, 1, 0, "t").Motors[0].TestOrder == 2);
Check("layout unknown frame -> null", MotorLayout.FromApMotorLayoutJson(apj, 7, 3, "t") == null);
var lj = BridgeMessages.MotorLayout(lx);
Check("layout message", lj.StartsWith("{\"type\":\"motorLayout\",\"frame\":\"QUAD/X\"") && lj.Contains("{\"n\":4,\"test\":2,\"rot\":\"CW\",\"roll\":-0.5,\"pitch\":-0.5}"));

// Optional: validate against the real file shipped with Mission Planner (set MP3DVIS_MPDIR)
var mpDir = Environment.GetEnvironmentVariable("MP3DVIS_MPDIR");
if (!string.IsNullOrEmpty(mpDir) && System.IO.File.Exists(System.IO.Path.Combine(mpDir, "APMotorLayout.json")))
{
    var txt = System.IO.File.ReadAllText(System.IO.Path.Combine(mpDir, "APMotorLayout.json"));
    var real = MotorLayout.FromApMotorLayoutJson(txt, 1, 1, "APMotorLayout.json");
    Check("real APMotorLayout.json QUAD/X == built-in", real != null && real.Describe().Replace("[APMotorLayout.json]", "") == MotorLayout.DefaultQuadX().Describe().Replace("[built-in]", ""));
    int found = 0;
    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(txt, "\"Class\":\\s*(\\d+),\\s*\"ClassName\":\\s*\"[^\"]*\",\\s*\"Type\":\\s*(\\d+)"))
        if (MotorLayout.FromApMotorLayoutJson(txt, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), "x") != null) found++;
    Check("real APMotorLayout.json: every layout parses (" + found + ")", found >= 70);
    Console.WriteLine("      " + real.Describe());
}

System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
Check("layout message under de-DE", BridgeMessages.MotorLayout(lx).Contains("\"roll\":-0.5,"));
Check("json under de-DE culture", new VehicleState { Latitude = 1.5 }.ToJson().Contains("\"lat\":1.5000000"));

Console.WriteLine(fails == 0 ? "ALL PASSED" : fails + " FAILED");
return fails;
