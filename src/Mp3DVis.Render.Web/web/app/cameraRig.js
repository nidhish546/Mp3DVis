/*
 * cameraRig.js - flight-simulator camera that never fights the user.
 *
 * Modes
 *   chase   - the aircraft is the camera pivot (Cesium lookAtTransform); the view is carried
 *             round with the aircraft's heading (smoothed, so it lags in turns). The mouse
 *             stays live: drag = orbit around the aircraft, wheel = zoom. Whatever the user
 *             sets is kept - the rig only carries the camera along, it never resets it.
 *   orbit   - same pivot, north-fixed (does not swing with the heading).
 *   free    - aircraft released; normal Cesium globe navigation.
 *   cockpit - eye point in the aircraft, full attitude incl. roll (mouse disabled).
 *   tower   - fixed observer at home looking at the aircraft (mouse disabled).
 *
 * Focus (auto-zoom) state machine - driven by main.js on EVENTS, never per telemetry packet:
 *   idle      no vehicle yet: 3/4 view of the parked aircraft
 *   flying    one camera.flyTo to the first live position (only when it is far away)
 *   settling  short blend from wherever the camera is to the chase offset
 *   tracking  steady state
 * Any mouse / touch / wheel input cancels flying or settling immediately.
 */

const D2R = Math.PI / 180.0;
const TRACKING = { chase: true, orbit: true };

export class CameraRig {
  constructor(viewer) {
    this.viewer = viewer;
    this.cam = viewer.scene.camera;
    this.ssc = viewer.scene.screenSpaceCameraController;
    this.mode = null;
    this.observer = null;              // Cartesian3, tower/VLOS origin
    this.state = 'idle';
    this.onEvent = () => {};           // diagnostics hook (main.js)

    this._T = new Cesium.Matrix4();
    this._Tinv = new Cesium.Matrix4();
    this._off = new Cesium.Cartesian3();
    this._tmp = new Cesium.Cartesian3();
    this._pivot = false;               // camera currently expressed in the aircraft's frame
    this._adoptCurrent = false;
    this._settleAfterAdopt = false;
    this._smoothHeading = null;
    this._settle = null;
    this._pendingInit = null;
    this._defaultFov = this.cam.frustum.fov;
    this.lastUserInputMs = 0;

    const canvas = viewer.scene.canvas;
    const touched = () => {
      this.lastUserInputMs = performance.now();
      if (this.state === 'flying') { this.cam.cancelFlight(); this._afterFlight(true); }
      if (this.state === 'settling') { this._settle = null; this.state = 'tracking'; }
    };
    for (const ev of ['pointerdown', 'wheel', 'touchstart']) canvas.addEventListener(ev, touched, { passive: true });
  }

  get tracking() { return !!TRACKING[this.mode]; }

  // ------------------------------------------------------------------ modes

  setMode(mode) {
    if (!mode || mode === this.mode) return;
    const prev = this.mode;
    this.mode = mode;
    const C = window.CFG.CAMERA;
    this.cam.frustum.fov = mode === 'cockpit' ? C.cockpit.fovDeg * D2R
      : (mode === 'tower' ? C.tower.fovDeg * D2R : this._defaultFov);
    this.cam.frustum.near = (mode === 'cockpit') ? 0.25 : 1.0;
    this.ssc.enableInputs = (mode !== 'cockpit' && mode !== 'tower');
    this.ssc.minimumZoomDistance = TRACKING[mode] ? C.minZoomM : 1.0;

    if (!TRACKING[mode]) {
      // A saved 'free' preference replayed at start-up must still open on the aircraft,
      // not on Cesium's default view from space: apply the pending framing once, then release.
      if (this._pendingInit && this._vehicle && this._vehicle.ready) {
        const w = this._pendingInit; this._pendingInit = null;
        const T = Cesium.Transforms.eastNorthUpToFixedFrame(this._vehicle.position);
        this.cam.lookAtTransform(T, new Cesium.HeadingPitchRange(w.h, w.p, w.r));
      }
      this._release();
    } else if (prev && !TRACKING[prev]) this._pendingInit = this._hpr(mode);
    this._smoothHeading = null;
    if (this.state === 'settling') { this._settle = null; this.state = 'tracking'; }
    this.onEvent('camera-mode', { mode });
  }

  setObserver(cartesian) { this.observer = cartesian; }

  _release() {
    if (this._pivot || !Cesium.Matrix4.equals(this.cam.transform, Cesium.Matrix4.IDENTITY)) {
      this.cam.lookAtTransform(Cesium.Matrix4.IDENTITY);   // keeps the camera where it is
    }
    this._pivot = false;
  }

  /** Desired offset for a view: h (absolute heading), p, r, and relH (heading relative to the aircraft). */
  _hpr(which, aircraftHeading) {
    const C = window.CFG.CAMERA;
    const c = C[which] || C.chase;
    const relH = (c.headingOffsetDeg || 0) * D2R;
    const h = which === 'orbit' ? 0 : (aircraftHeading || 0) + relH;
    return { h, relH, p: c.pitchDeg * D2R, r: c.range };
  }

  /** Local ENU offset of a camera at range r looking at the origin with heading h, pitch p. */
  static offsetOf(h, p, r, out) {
    const cp = Math.cos(p);
    return Cesium.Cartesian3.fromElements(-Math.sin(h) * cp * r, -Math.cos(h) * cp * r, -Math.sin(p) * r, out);
  }

  // ------------------------------------------------------------------ focus

  /** Initial view with no vehicle: a 3/4 view of the parked aircraft. */
  idleView(vehicle) {
    this.state = 'idle';
    this._vehicle = vehicle;
    if (TRACKING[this.mode]) this._pendingInit = this._hpr('idle', vehicle.hpr.heading);
  }

  /**
   * Bring the aircraft into view. Called ONCE for the first live position, and again only
   * for an explicit re-center or when a reconnected vehicle is somewhere else entirely.
   */
  focus(vehicle, reason) {
    const C = window.CFG.CAMERA;
    if (this.mode === 'cockpit' || this.mode === 'tower') { this.state = 'tracking'; return; }
    const target = vehicle.position;
    const dist = Cesium.Cartesian3.distance(this.cam.positionWC, target);
    const want = this._hpr(this.mode === 'orbit' ? 'orbit' : 'chase', vehicle.hpr.heading);
    this.onEvent('camera-focus', { reason, mode: this.mode, fromDistanceM: Math.round(dist),
      rangeM: want.r, method: dist > C.focus.flyIfFartherThanM ? 'flyTo' : 'settle' });

    if (dist > C.focus.flyIfFartherThanM) {
      this._release();
      this.state = 'flying';
      const off = CameraRig.offsetOf(want.h, want.p, want.r, new Cesium.Cartesian3());
      const T = Cesium.Transforms.eastNorthUpToFixedFrame(target);
      const dest = Cesium.Matrix4.multiplyByPoint(T, off, new Cesium.Cartesian3());
      this.cam.flyTo({
        destination: dest,
        orientation: { heading: want.h, pitch: want.p, roll: 0 },
        duration: C.focus.flyDurationSec,
        complete: () => this._afterFlight(false),
        cancel: () => this._afterFlight(true),
      });
    } else if (TRACKING[this.mode]) {
      this.state = 'settling';
      this._settle = { t: 0, dur: C.focus.settleSec, from: null, want };
    } else {
      this.state = 'tracking';
    }
  }

  _afterFlight(cancelled) {
    if (this.state !== 'flying') return;
    this.state = 'tracking';
    if (!TRACKING[this.mode]) return;
    // Pivot on the aircraft from wherever the camera ended up (no jump); if the flight
    // completed normally, settle the few metres the aircraft moved during the flight.
    this._adoptCurrent = true;
    this._settleAfterAdopt = !cancelled;
  }

  // ------------------------------------------------------------------ per frame

  update(vehicle, dt) {
    if (!vehicle.ready || !this.mode || this.state === 'flying' || this.mode === 'free') return;
    const cam = this.cam;
    const pos = vehicle.position;
    const hpr = vehicle.hpr;

    if (this.mode === 'cockpit') { this._cockpit(pos, hpr); return; }
    if (this.mode === 'tower') { this._tower(pos); return; }

    // ---------------- chase / orbit: the aircraft is the pivot ----------------
    const T = Cesium.Transforms.eastNorthUpToFixedFrame(pos, Cesium.Ellipsoid.WGS84, this._T);

    if (this._pendingInit) {
      const w = this._pendingInit; this._pendingInit = null;
      cam.lookAtTransform(T, new Cesium.HeadingPitchRange(w.h, w.p, w.r));
      this._pivot = true;
      this._smoothHeading = hpr.heading;
      return;
    }
    if (!this._pivot || this._adoptCurrent) {
      Cesium.Matrix4.inverseTransformation(T, this._Tinv);
      const local = Cesium.Matrix4.multiplyByPoint(this._Tinv, cam.positionWC, this._off);
      if (Cesium.Cartesian3.magnitude(local) < 1e-3) CameraRig.offsetOf(0, -0.3, 30, local);
      cam.lookAtTransform(T, Cesium.Cartesian3.clone(local, this._tmp));
      this._pivot = true;
      this._adoptCurrent = false;
      this._smoothHeading = hpr.heading;
      if (this._settleAfterAdopt) {
        this._settleAfterAdopt = false;
        this.state = 'settling';
        this._settle = { t: 0, dur: window.CFG.CAMERA.focus.settleSec, from: null,
          want: this._hpr(this.mode === 'orbit' ? 'orbit' : 'chase', hpr.heading) };
      }
      return;
    }

    // Offset of the camera in the aircraft's ENU frame - includes every user orbit/zoom.
    const off = Cesium.Cartesian3.clone(cam.position, this._off);

    if (this.mode === 'chase') {
      const k = 1.0 - Math.exp(-(window.CFG.CAMERA.chase.headingStiffness || 1.6) * dt);
      if (this._smoothHeading === null) this._smoothHeading = hpr.heading;
      const before = this._smoothHeading;
      this._smoothHeading = lerpAngle(before, hpr.heading, k);
      const dh = this._smoothHeading - before;
      if (Math.abs(dh) > 1e-7) rotateZ(off, dh);
    }

    if (this.state === 'settling' && this._settle) {
      const s = this._settle;
      if (!s.from) s.from = Cesium.Cartesian3.clone(off);
      s.t += dt;
      const f = Math.min(1, s.t / s.dur);
      const e = f * f * (3 - 2 * f);
      const w = s.want;
      const h = this.mode === 'chase' ? this._smoothHeading + w.relH : w.h;
      const to = CameraRig.offsetOf(h, w.p, w.r, this._tmp);
      Cesium.Cartesian3.lerp(s.from, to, e, off);
      if (this.mode === 'chase' && f < 1) {
        // keep the blend's start point turning with the aircraft as well
        const dh = this._smoothHeading - (s.lastH ?? this._smoothHeading);
        if (Math.abs(dh) > 1e-7) rotateZ(s.from, dh);
      }
      s.lastH = this._smoothHeading;
      if (f >= 1) { this._settle = null; this.state = 'tracking'; }
    }

    cam.lookAtTransform(T, off);
  }

  _cockpit(pos, hpr) {
    const C = window.CFG.CAMERA;
    this._release();
    const T = Cesium.Transforms.eastNorthUpToFixedFrame(pos, Cesium.Ellipsoid.WGS84, this._T);
    const h = hpr.heading;
    Cesium.Cartesian3.fromElements(Math.sin(h) * C.cockpit.eyeForward, Math.cos(h) * C.cockpit.eyeForward,
      C.cockpit.eyeUp, this._off);
    const eye = Cesium.Matrix4.multiplyByPoint(T, this._off, new Cesium.Cartesian3());
    this.cam.setView({ destination: eye, orientation: { heading: hpr.heading, pitch: hpr.pitch, roll: hpr.roll } });
  }

  _tower(pos) {
    if (!this.observer) return;
    this._release();
    let obs = this.observer;
    // Parked on the observer spot itself (no home yet / aircraft at home): stand 30 m south,
    // 6 m up, so the tower view never looks from inside the aircraft or into the ground.
    if (Cesium.Cartesian3.distance(pos, obs) < 15) {
      const T = Cesium.Transforms.eastNorthUpToFixedFrame(pos, Cesium.Ellipsoid.WGS84, this._T);
      obs = Cesium.Matrix4.multiplyByPoint(T, Cesium.Cartesian3.fromElements(0, -30, 6, this._tmp), new Cesium.Cartesian3());
    }
    const dir = Cesium.Cartesian3.subtract(pos, obs, new Cesium.Cartesian3());
    if (Cesium.Cartesian3.magnitude(dir) < 1e-3) return;
    Cesium.Cartesian3.normalize(dir, dir);
    const geoUp = Cesium.Ellipsoid.WGS84.geodeticSurfaceNormal(obs, new Cesium.Cartesian3());
    const right = Cesium.Cartesian3.cross(dir, geoUp, new Cesium.Cartesian3());
    const up = Cesium.Cartesian3.magnitude(right) < 1e-6 ? Cesium.Cartesian3.UNIT_Z
      : Cesium.Cartesian3.normalize(Cesium.Cartesian3.cross(right, dir, new Cesium.Cartesian3()), new Cesium.Cartesian3());
    this.cam.setView({ destination: obs, orientation: { direction: dir, up } });
  }
}

/** Rotate a local ENU vector so its azimuth (clockwise from north) increases by dh. */
function rotateZ(v, dh) {
  const c = Math.cos(dh), s = Math.sin(dh);
  const x = v.x * c + v.y * s;
  const y = -v.x * s + v.y * c;
  v.x = x; v.y = y;
}

function lerpAngle(a, b, t) {
  let d = ((b - a + Math.PI) % (Math.PI * 2)) - Math.PI;
  if (d < -Math.PI) d += Math.PI * 2;
  return a + d * t;
}
