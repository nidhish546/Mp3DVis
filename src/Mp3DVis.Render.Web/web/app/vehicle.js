/*
 * vehicle.js - loads aircraft.glb and drives it from a pose.
 *
 * This is the file that turns telemetry into a moving aircraft. Two distinct
 * mechanisms are at work and it is important not to confuse them:
 *
 *   1. WHOLE-AIRCRAFT position + attitude  ->  model.modelMatrix
 *      The body is NOT a node you rotate. Pitch/roll/yaw are applied to the
 *      entire model via its model matrix, built from lat/lon/height + HPR.
 *
 *   2. MOVING PARTS (rotors, propeller, control surfaces, gimbal)
 *      ->  model.getNode(name).matrix
 *      Each is an independent glTF node with a hub- or hinge-centred origin,
 *      so a single rotation matrix is all that is needed. No offset maths.
 *
 * There are NO animation clips in the GLB. Every moving part is driven
 * procedurally from telemetry, which is exactly what we want: a baked clip
 * could not follow live rotor RPM or control deflection.
 */

const D2R = Math.PI / 180.0;

export class Vehicle {
  constructor(viewer) {
    this.viewer = viewer;
    this.model = null;
    this.ready = false;

    this._nodes = {};          // name -> ModelNode
    this._result = {};         // name -> preallocated Matrix4 (avoids GC churn)
    // Independent rotor state, one entry per GLB rotor node (see _buildRotors):
    //   { node, sense, phase, rate, feather, motors: [ArduPilot motor numbers] }
    this.rotors = {};
    this.pusher = { node: null, sense: 1, phase: 0, rate: 0 };
    this.motorToNode = {};       // ArduPilot motor number -> rotor node name
    this.layout = null;

    this._scratchM3 = new Cesium.Matrix3();
    this._scratchM4 = new Cesium.Matrix4();
    this._hpr = new Cesium.HeadingPitchRoll();
    this._pos = new Cesium.Cartesian3();
    this._enu = new Cesium.Matrix4();
    this._local = new Cesium.Matrix4();
    this._mm = new Cesium.Matrix4();
    this._q = new Cesium.Quaternion();
    this.navHpr = new Cesium.HeadingPitchRoll();
    this._staleLevel = -1;
    this.lat = 0; this.lon = 0; this.hae = 0;
  }

  async load() {
    const C = window.CFG.MODEL;

    this.model = await Cesium.Model.fromGltfAsync({
      url: C.url,
      scale: C.scale,
      minimumPixelSize: C.minimumPixelSize,
      maximumScale: C.maximumScale,
      incrementallyLoadTextures: false,
    });

    this.viewer.scene.primitives.add(this.model);

    // fromGltfAsync resolves once the glTF is parsed, but nodes are not
    // addressable until the model reports ready. Calling getNode before that
    // returns undefined and the rig silently does nothing - a very easy bug
    // to ship, because the aircraft still appears and still moves.
    await new Promise((resolve) => {
      if (this.model.ready) return resolve();
      const remove = this.model.readyEvent.addEventListener(() => {
        remove();
        resolve();
      });
    });

    this._cacheNodes();
    this._buildRotors();
    this.setMotorLayout(window.CFG.MOTORS.defaultLayout);
    this.ready = true;
    return this;
  }

  _cacheNodes() {
    const N = window.CFG.NODES;
    const want = [];

    for (const r of N.liftRotors) {
      want.push(r, r + N.bladesSuffix, r + N.discSuffix);
    }
    want.push(N.pusher, N.pusher + N.bladesSuffix, N.pusher + N.discSuffix);
    want.push(...Object.values(N.controls));
    want.push(N.gimbalYaw, N.gimbalPitch);

    const missing = [];
    for (const name of want) {
      const node = this.model.getNode(name);
      if (!node) { missing.push(name); continue; }
      this._nodes[name] = node;
      this._result[name] = new Cesium.Matrix4();
    }
    if (missing.length) {
      console.error('[vehicle] MISSING GLB NODES:', missing,
        '- the asset does not match config.js NODES. Rig will be inert.');
    } else {
      console.log(`[vehicle] rig ready, ${want.length} nodes bound`);
    }
    this.boundNodeCount = want.length - missing.length;
    this.missingNodes = missing;
  }

  /**
   * One independent rotor per lift-rotor node. The rotor's hub position is read from the
   * GLB itself (node originalMatrix translation, glTF frame: +X right wing, +Y up, -Z nose),
   * so the motor->rotor assignment never relies on node-name guessing.
   */
  _buildRotors() {
    const N = window.CFG.NODES;
    for (const name of N.liftRotors) {
      const node = this._nodes[name];
      if (!node) continue;
      const t = Cesium.Matrix4.getTranslation(node.originalMatrix, new Cesium.Cartesian3());
      this.rotors[name] = {
        node: name, right: t.x, forward: -t.z,
        sense: N.liftRotorSense[name] || 1,
        phase: 0, rate: 0, motors: [], output: 0, pwm: 0,
      };
    }
    this.pusher.node = this._nodes[N.pusher] ? N.pusher : null;
    this.pusher.sense = window.CFG.MOTORS.pusherDirection || 1;
    this.rotorNodes = Object.values(this.rotors).map((r) =>
      ({ node: r.node, right: +r.right.toFixed(3), forward: +r.forward.toFixed(3) }));
  }

  /**
   * Map ArduPilot motors onto rotor nodes using the frame layout (APMotorLayout.json
   * roll/pitch factors: forward = +pitch, right = -roll). Each motor goes to the rotor node
   * in the same direction from the CG (greedy unique assignment by angular distance), and
   * the rotor's spin sense comes from the layout's CW/CCW unless config overrides it.
   */
  setMotorLayout(layout) {
    if (!layout || !layout.motors || !layout.motors.length) return;
    this.layout = layout;
    const rotors = Object.values(this.rotors);
    for (const r of rotors) r.motors = [];
    this.motorToNode = {};
    const ang = (f, r) => Math.atan2(r, f);
    const pairs = [];
    for (const m of layout.motors) {
      const am = ang(m.pitch, -m.roll);
      for (const r of rotors) {
        let d = Math.abs(am - ang(r.forward, r.right));
        if (d > Math.PI) d = 2 * Math.PI - d;
        pairs.push({ m, r, d });
      }
    }
    pairs.sort((a, b) => a.d - b.d);
    const usedM = new Set(), usedR = new Set();
    for (const p of pairs) {                 // one motor per rotor first ...
      if (usedM.has(p.m.n) || usedR.has(p.r.node)) continue;
      usedM.add(p.m.n); usedR.add(p.r.node);
      this._assign(p.m, p.r);
    }
    for (const p of pairs) {                 // ... then any extra motors (hexa/octa) to the nearest rotor
      if (usedM.has(p.m.n)) continue;
      usedM.add(p.m.n);
      this._assign(p.m, p.r);
    }
    const ovr = window.CFG.MOTORS.directionOverride || {};
    for (const r of rotors) if (ovr[r.node]) r.sense = ovr[r.node] > 0 ? 1 : -1;
  }

  _assign(m, r) {
    r.motors.push(m.n);
    this.motorToNode[m.n] = r.node;
    if (m.rot) r.sense = m.rot.toUpperCase() === 'CW' ? -1 : +1;
  }

  /** Human-readable mapping for diagnostics: [{motor, test, node, dir}] */
  describeMapping() {
    const L = this.layout ? this.layout.motors : [];
    return L.map((m) => ({ motor: m.n, test: m.test ? String.fromCharCode(64 + m.test) : '?',
      node: this.motorToNode[m.n] || '-', dir: m.rot || '?' }));
  }

  // ------------------------------------------------------------------
  // 1. WHOLE-AIRCRAFT POSE
  // ------------------------------------------------------------------

  /**
   * Convert a MAVLink attitude (radians: yaw 0=N +CW, pitch +nose-up, roll +right-wing-down)
   * into the model-space orientation quaternion, applying the MEASURED calibration in
   * config.js ATTITUDE. Interpolation is done on these quaternions (SLERP), never on Euler
   * angles, so there is no wobble or wrong-way spin through north or near +-90 deg pitch.
   */
  toModelQuat(yaw, pitch, roll, result) {
    const A = window.CFG.ATTITUDE;
    let h = yaw + A.headingOffsetDeg * D2R;
    let p = pitch + A.pitchOffsetDeg * D2R;
    let r = roll + A.rollOffsetDeg * D2R;
    if (A.invertHeading) h = -h;
    if (A.invertPitch) p = -p;
    if (A.invertRoll) r = -r;
    this._hpr.heading = h; this._hpr.pitch = p; this._hpr.roll = r;
    return Cesium.Quaternion.fromHeadingPitchRoll(this._hpr, result || new Cesium.Quaternion());
  }

  /**
   * Place the whole aircraft.
   * @param {number} lat,lon  degrees
   * @param {number} hae      height above the WGS84 ELLIPSOID, metres
   * @param {Cesium.Quaternion} q  model orientation from toModelQuat (possibly slerped)
   * @param {number} yaw,pitch,roll  the matching MAVLink attitude (radians) - used by the cameras
   */
  setPoseQ(lat, lon, hae, q, yaw, pitch, roll) {
    if (!this.ready) return;
    Cesium.Cartesian3.fromDegrees(lon, lat, hae, Cesium.Ellipsoid.WGS84, this._pos);
    const enu = Cesium.Transforms.eastNorthUpToFixedFrame(this._pos, Cesium.Ellipsoid.WGS84, this._enu);
    const rot = Cesium.Matrix3.fromQuaternion(q, this._scratchM3);
    const local = Cesium.Matrix4.fromRotationTranslation(rot, Cesium.Cartesian3.ZERO, this._local);
    Cesium.Matrix4.multiply(enu, local, this._mm);
    this.model.modelMatrix = this._mm;       // Cesium diffs against its own copy each frame
    this.navHpr.heading = yaw; this.navHpr.pitch = pitch; this.navHpr.roll = roll;
    this.lat = lat; this.lon = lon; this.hae = hae;
  }

  /** Convenience for callers with Euler angles only (tests, idle pose). */
  setPose(lat, lon, hae, yaw, pitch, roll) {
    this.setPoseQ(lat, lon, hae, this.toModelQuat(yaw, pitch, roll, this._q), yaw, pitch, roll);
  }

  get position() { return this._pos; }
  /** Attitude in MAVLink/navigation terms (heading from north, +CW) - what cameras need. */
  get hpr() { return this.navHpr; }

  // ------------------------------------------------------------------
  // 2. MOVING PARTS
  // ------------------------------------------------------------------

  _setNodeRotation(name, axis, angle) {
    const node = this._nodes[name];
    if (!node) return;

    let m3;
    if (axis === 'x') m3 = Cesium.Matrix3.fromRotationX(angle, this._scratchM3);
    else if (axis === 'y') m3 = Cesium.Matrix3.fromRotationY(angle, this._scratchM3);
    else m3 = Cesium.Matrix3.fromRotationZ(angle, this._scratchM3);

    const rot = Cesium.Matrix4.fromRotationTranslation(
      m3, Cesium.Cartesian3.ZERO, this._scratchM4);

    // originalMatrix carries the node's authored translation (hub / hinge
    // position). Post-multiplying rotates about the node's OWN origin, which
    // is why the rotors spin about their hubs and the ailerons hinge at the
    // hinge line rather than swinging around the aircraft CG.
    // NOTE: Cesium requires whole-matrix ASSIGNMENT - mutating elements of
    // node.matrix in place has no effect.
    node.matrix = Cesium.Matrix4.multiply(
      node.originalMatrix, rot, this._result[name]);
  }

  _show(name, visible) {
    const n = this._nodes[name];
    if (n) n.show = visible;
  }

  /**
   * Drive every lift rotor and the pusher INDEPENDENTLY. Called every rendered frame with
   * the latest known outputs - animation never waits for a telemetry packet.
   *
   * @param {number} dt              seconds since last frame (0 = frozen, e.g. telemetry lost)
   * @param {object|null} motorOut   { motorNumber: output 0..1 } from SERVO_OUTPUT_RAW, or
   *                                 null when per-motor outputs are unavailable
   * @param {number} liftFallback    0..1 used for ALL rotors only when motorOut is null
   * @param {number} pushOut         0..1 pusher output
   * @param {boolean} feathered      fixed-wing: stopped lift rotors align fore-and-aft
   */
  updateRotors(dt, motorOut, liftFallback, pushOut, feathered) {
    if (!this.ready) return;
    const N = window.CFG.NODES;
    const S = window.CFG.SPIN;

    for (const name in this.rotors) {
      const r = this.rotors[name];
      let o;
      if (motorOut) {
        o = 0;
        for (const m of r.motors) if (motorOut[m] > o) o = motorOut[m];
      } else o = liftFallback || 0;
      r.output = o;
      this._spin(r, o, S.liftMaxRadPerSec, dt);

      let angle = r.phase;
      if (feathered && r.rate < 1.0) {
        // stopped in cruise: settle to the feather angle instead of an arbitrary stop angle
        r.phase = approachAngle(r.phase, S.featherAngle, dt * 4.0);
        angle = r.phase;
      }
      this._setNodeRotation(name, S.liftAxis, angle);
      const spinning = r.rate > S.discThresholdRadPerSec;
      this._show(name + N.bladesSuffix, !spinning);
      this._show(name + N.discSuffix, spinning);
    }

    const p = this.pusher;
    if (p.node) {
      this._spin(p, pushOut || 0, S.pusherMaxRadPerSec, dt);
      this._setNodeRotation(p.node, S.pusherAxis, p.phase);
      const ps = p.rate > S.discThresholdRadPerSec;
      this._show(p.node + N.bladesSuffix, !ps);
      this._show(p.node + N.discSuffix, ps);
    }
  }

  /** Visualised speed from a normalised output (NOT rpm), first-order spin-up/down. */
  _spin(r, output, maxRate, dt) {
    const S = window.CFG.SPIN;
    const o = clamp01(output);
    const target = o <= S.outputDeadband ? 0 : S.minVisibleRadPerSec + (maxRate - S.minVisibleRadPerSec) * o;
    if (dt > 0) {
      const tau = target > r.rate ? S.spinUpSec : S.spinDownSec;
      r.rate += (target - r.rate) * (1 - Math.exp(-dt / tau));
      if (target === 0 && r.rate < 3.0) r.rate = 0;
      r.phase = (r.phase + r.rate * dt * (r.sense || 1)) % (Math.PI * 2);
    }
  }

  /**
   * Control surface deflections, each -1..+1.
   * Ailerons move differentially (one up, one down) as on the real aircraft.
   */
  updateControls(aileron, elevator, rudder) {
    if (!this.ready) return;
    const N = window.CFG.NODES.controls;
    const C = window.CFG.CONTROLS;

    const a = clampPM1(aileron) * C.aileronMax;
    this._setNodeRotation(N.aileronR, 'x', +a);
    this._setNodeRotation(N.aileronL, 'x', -a);
    this._setNodeRotation(N.elevator, 'x', clampPM1(elevator) * C.elevatorMax);
    const rud = clampPM1(rudder) * C.rudderMax;
    this._setNodeRotation(N.rudderL, 'y', rud);
    this._setNodeRotation(N.rudderR, 'y', rud);
  }

  /** Camera gimbal, radians. */
  updateGimbal(yaw, pitch) {
    if (!this.ready) return;
    const N = window.CFG.NODES;
    this._setNodeRotation(N.gimbalYaw, 'y', yaw);
    this._setNodeRotation(N.gimbalPitch, 'x', pitch);
  }

  /** Telemetry staleness treatment - never fly smoothly on dead data. */
  setStale(level) {
    if (!this.ready || level === this._staleLevel) return;   // only touch the model on change
    this._staleLevel = level;
    // 0 = live, 1 = predicted, 2 = stale
    this.model.color = level === 0
      ? Cesium.Color.WHITE
      : (level === 1 ? Cesium.Color.WHITE.withAlpha(0.72)
                     : Cesium.Color.LIGHTSLATEGRAY.withAlpha(0.45));
    this.model.colorBlendMode = Cesium.ColorBlendMode.MIX;
    this.model.colorBlendAmount = level === 2 ? 0.55 : 0.0;
  }

  setVisible(v) { if (this.model) this.model.show = v; }
}

function approachAngle(a, b, k) {
  let d = ((b - a + Math.PI) % (Math.PI * 2)) - Math.PI;
  if (d < -Math.PI) d += Math.PI * 2;
  return a + d * Math.min(1, k);
}
function clamp01(x) { return x < 0 ? 0 : (x > 1 ? 1 : (x || 0)); }
function clampPM1(x) { return x < -1 ? -1 : (x > 1 ? 1 : (x || 0)); }
