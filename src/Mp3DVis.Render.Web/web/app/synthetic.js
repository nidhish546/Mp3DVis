/*
 * synthetic.js - scripted quadplane sortie, JS side (protocol v2 poses).
 *
 * ONLY used when the page runs in a plain browser with no C# host, so the web layer can
 * be developed without Mission Planner. Never on the flight path in production.
 */

export const HOME = { lat: 12.97160, lon: 77.59460, msl: 900.0 };

// ArduPilot QUAD/X as in Mission Planner's APMotorLayout.json; SITL-style outputs
// SERVO5..8 = Motor1..4, SERVO3 = throttle (pusher).
export const SIM_LAYOUT = {
  frame: 'QUAD/X (synthetic)', src: 'synthetic',
  motors: [
    { n: 1, test: 1, rot: 'CCW', roll: -0.5, pitch: 0.5 },
    { n: 2, test: 3, rot: 'CCW', roll: 0.5, pitch: -0.5 },
    { n: 3, test: 4, rot: 'CW', roll: 0.5, pitch: 0.5 },
    { n: 4, test: 2, rot: 'CW', roll: -0.5, pitch: -0.5 },
  ],
};
const MOTOR_CH = { 1: 5, 2: 6, 3: 7, 4: 8 };
const TEST_ORDER = [1, 4, 2, 3];      // motor numbers for test A, B, C, D (QUAD/X)
const D2R = Math.PI / 180.0;

export function syntheticPose(nowMs) {
  const T = (nowMs / 1000.0) % 128.0;

  let alt, lift, push, vtol, phase, landed, yaw = 0, pitch = 0, roll = 0;
  let lat = HOME.lat, lon = HOME.lon;

  let testMotor = 0;
  if (T < 8) {
    // disarmed motor test, like Mission Planner "Test motor A..D" at 15 % for 1.5 s each
    alt = 0; lift = 0; push = 0; vtol = 'MC'; phase = 'DISARMED'; landed = 'ON_GROUND';
    const k = Math.floor(T / 2);
    if (T - k * 2 < 1.5) testMotor = TEST_ORDER[k];
  } else if (T < 13) {
    alt = 0; lift = 0; push = 0; vtol = 'MC'; phase = T > 12 ? 'ARMED' : 'DISARMED'; landed = 'ON_GROUND';
  } else if (T < 28) {
    const f = (T - 13) / 15;
    alt = 60 * f; lift = 0.85; push = 0; pitch = 3 * D2R;
    vtol = 'MC'; phase = 'VTOL_TAKEOFF'; landed = 'TAKEOFF';
  } else if (T < 38) {
    const f = (T - 28) / 10;
    alt = 60 + 20 * f; lift = 0.85 * (1 - f); push = f; pitch = 5 * D2R;
    vtol = 'TRANS_FW'; phase = 'TRANSITION'; landed = 'IN_AIR';
  } else if (T < 93) {
    const f = (T - 38) / 55;
    alt = 80 + 15 * Math.sin(f * Math.PI * 2);
    lift = 0; push = 0.92; vtol = 'FW'; phase = 'FIXED_WING'; landed = 'IN_AIR';
    const turns = f * Math.PI * 4;
    yaw = turns % (Math.PI * 2);
    roll = 20 * D2R * Math.cos(turns);
    pitch = 2 * D2R + 4 * D2R * Math.cos(f * Math.PI * 2);
    const R = 0.0045;
    lat = HOME.lat + R * Math.cos(turns);
    lon = HOME.lon + R * Math.sin(turns) * 1.03;
  } else if (T < 105) {
    const f = (T - 93) / 12;
    alt = 95 - 35 * f; lift = f; push = 0.92 * (1 - f); pitch = -3 * D2R;
    vtol = 'TRANS_MC'; phase = 'TRANSITION_BACK'; landed = 'IN_AIR';
    lat = HOME.lat + 0.0045 * (1 - f);
  } else if (T < 124) {
    const f = (T - 105) / 19;
    alt = 60 * (1 - f); lift = 0.72; push = 0; pitch = -1 * D2R;
    vtol = 'MC'; phase = 'VTOL_LANDING'; landed = 'LANDING';
  } else {
    alt = 0; lift = 0; push = 0; vtol = 'MC'; phase = 'LANDED'; landed = 'ON_GROUND';
  }

  const armed = T > 12;
  const mot = [1, 2, 3, 4].map((n) => {
    let o = testMotor ? (n === testMotor ? 0.15 : 0) : (armed ? Math.max(lift, 0.08) : 0);
    if (vtol === 'FW') o = 0;
    return { n, ch: MOTOR_CH[n], pwm: Math.round(1000 + 1000 * o), o };
  });
  const pp = { ch: 3, pwm: Math.round(1100 + 800 * push), o: push };

  return {
    t: nowMs, seq: 0, mot, pp,
    pos: { lat, lon, fix: true, msl: HOME.msl + alt, rel: alt, agl: alt },
    att: { y: yaw, p: pitch, r: roll },
    air: { tas: push * 22, gs: push * 21, vs: 0 },
    st: { mode: testMotor ? 'MOTOR TEST ' + 'ABCD'[TEST_ORDER.indexOf(testMotor)] : 'AUTO', armed, phase, vtol, landed, src: 'sim/sim' },
    act: { lift, push, ail: -roll / (25 * D2R), elev: pitch / (15 * D2R), rud: 0 },
  };
}
