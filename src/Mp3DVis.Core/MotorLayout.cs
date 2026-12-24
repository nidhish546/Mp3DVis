using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Mp3DVis.Core
{
    /// <summary>One motor of an ArduPilot frame, as in Mission Planner's APMotorLayout.json.</summary>
    public sealed class LayoutMotor
    {
        public int Number;          // ArduPilot motor number (MotorN = SERVOn_FUNCTION 32+N)
        public int TestOrder;       // MAV_CMD_DO_MOTOR_TEST sequence: 1 = "Test motor A"
        public string Rotation;     // "CW" / "CCW" seen from above
        public double RollFactor;   // negative = right side
        public double PitchFactor;  // positive = front
    }

    /// <summary>
    /// ArduPilot motor layout for one FRAME_CLASS / FRAME_TYPE (Q_FRAME_CLASS / Q_FRAME_TYPE on a
    /// quadplane). Source of truth is the APMotorLayout.json that Mission Planner itself ships and
    /// uses for its Motor Test page ("AP_Motors library test"), so the visualisation and MP's
    /// "Test motor A/B/C/D" buttons agree by construction. A built-in QUAD/X table is the fallback.
    /// </summary>
    public sealed class MotorLayout
    {
        public int FrameClass, FrameType;
        public string ClassName = "", TypeName = "", Source = "";
        public readonly List<LayoutMotor> Motors = new List<LayoutMotor>();

        /// <summary>ArduPilot QUAD/X (FRAME_CLASS 1, FRAME_TYPE 1) - identical to APMotorLayout.json.</summary>
        public static MotorLayout DefaultQuadX()
        {
            var l = new MotorLayout { FrameClass = 1, FrameType = 1, ClassName = "QUAD", TypeName = "X", Source = "built-in" };
            l.Motors.Add(new LayoutMotor { Number = 1, TestOrder = 1, Rotation = "CCW", RollFactor = -0.5, PitchFactor = 0.5 });
            l.Motors.Add(new LayoutMotor { Number = 2, TestOrder = 3, Rotation = "CCW", RollFactor = 0.5, PitchFactor = -0.5 });
            l.Motors.Add(new LayoutMotor { Number = 3, TestOrder = 4, Rotation = "CW", RollFactor = 0.5, PitchFactor = 0.5 });
            l.Motors.Add(new LayoutMotor { Number = 4, TestOrder = 2, Rotation = "CW", RollFactor = -0.5, PitchFactor = -0.5 });
            return l;
        }

        private static readonly Regex LayoutRx = new Regex(
            "\\{\\s*\"Class\"\\s*:\\s*(\\d+)\\s*,\\s*\"ClassName\"\\s*:\\s*\"([^\"]*)\"\\s*,\\s*\"Type\"\\s*:\\s*(\\d+)\\s*,\\s*\"TypeName\"\\s*:\\s*\"([^\"]*)\"\\s*,\\s*\"motors\"\\s*:\\s*\\[(.*?)\\]\\s*\\}",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        private static readonly Regex MotorRx = new Regex(
            "\\{\\s*\"Number\"\\s*:\\s*(\\d+)\\s*,\\s*\"TestOrder\"\\s*:\\s*(\\d+)\\s*,\\s*\"Rotation\"\\s*:\\s*\"([^\"]*)\"\\s*,\\s*\"Roll\"\\s*:\\s*([-+0-9.eE]+)\\s*,\\s*\"Pitch\"\\s*:\\s*([-+0-9.eE]+)\\s*\\}",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);

        /// <summary>Finds the layout for frame class/type in APMotorLayout.json text. Null if absent.</summary>
        public static MotorLayout FromApMotorLayoutJson(string json, int frameClass, int frameType, string source)
        {
            if (string.IsNullOrEmpty(json)) return null;
            foreach (Match lm in LayoutRx.Matches(json))
            {
                if (int.Parse(lm.Groups[1].Value, CultureInfo.InvariantCulture) != frameClass) continue;
                if (int.Parse(lm.Groups[3].Value, CultureInfo.InvariantCulture) != frameType) continue;
                var l = new MotorLayout
                {
                    FrameClass = frameClass, FrameType = frameType,
                    ClassName = lm.Groups[2].Value, TypeName = lm.Groups[4].Value, Source = source ?? "",
                };
                foreach (Match mm in MotorRx.Matches(lm.Groups[5].Value))
                {
                    l.Motors.Add(new LayoutMotor
                    {
                        Number = int.Parse(mm.Groups[1].Value, CultureInfo.InvariantCulture),
                        TestOrder = int.Parse(mm.Groups[2].Value, CultureInfo.InvariantCulture),
                        Rotation = mm.Groups[3].Value,
                        RollFactor = double.Parse(mm.Groups[4].Value, NumberStyles.Float, CultureInfo.InvariantCulture),
                        PitchFactor = double.Parse(mm.Groups[5].Value, NumberStyles.Float, CultureInfo.InvariantCulture),
                    });
                }
                return l.Motors.Count > 0 ? l : null;
            }
            return null;
        }

        /// <summary>"M1(A,FR,CCW) M2(C,RL,CCW) ..." for the log.</summary>
        public string Describe()
        {
            var parts = new List<string>();
            foreach (var m in Motors)
            {
                string side = (m.PitchFactor > 0.05 ? "F" : m.PitchFactor < -0.05 ? "R" : "") +
                              (m.RollFactor < -0.05 ? "R" : m.RollFactor > 0.05 ? "L" : "");
                parts.Add("M" + m.Number + "(test " + (char)('A' + m.TestOrder - 1) + "," + side + "," + m.Rotation + ")");
            }
            return ClassName + "/" + TypeName + " [" + Source + "]: " + string.Join(" ", parts);
        }
    }
}
