/*
 * main.js - viewer bootstrap and render loop.
 *
 * The 3D scene is created ONCE and lives for the lifetime of the page; telemetry never
 * recreates anything. No Cesium ion token; online map sources are chosen in map.js.
 *
 * States, kept strictly separate:
 *   renderer running         - always, as soon as Cesium + aircraft.glb are loaded
 *   no vehicle seen yet      - aircraft parked at the idle position (last known position)
 *   live telemetry           - aircraft follows the vehicle, interpolated at display rate
 *   telemetry lost           - aircraft frozen at the last valid state, drawn greyed
 */

import { Vehicle } from './vehicle.js';
import { CameraRig } from './cameraRig.js';
import { Bridge } from './bridge.js';
import { Visibility } from './visibility.js';
import { syntheticPose, HOME as SIM_HOME, SIM_LAYOUT } from './synthetic.js';
import { baseLayer, addDetailImagery, loadTerrain, mapInfo, setDiag } from './map.js';

const CFG = window.CFG;
const D2R = Math.PI / 180.0;
let viewer, vehicle, rig, bridge, visibility;
let lastFrameMs = performance.now();
let devMode = false;
let lastSynthMs = 0;

const home = { set: false, lat: 0, lon: 0, msl: 0 };
const idle = { lat: CFG.IDLE.lat, lon: CFG.IDLE.lon, yaw: CFG.IDLE.yawDeg * D2R };
// Ground reference (see config.js ALTITUDE): exact DEM height at home, plus a smoothed
// sample of the DRAWN surface under the aircraft for the terrain floor.
const ground = { sampler: () => Promise.resolve(0), home: null, homeKey: '', floor: null, floorKey: '', gen: 0 };
const focus = { firstPose: false, firstFix: false, focused: false, lastLive: null, lastFixPos: null };
const motorLog = { active: {} };
const qScratch = new Cesium.Quaternion();
const stats = { frames: 0, since: performance.now(), fps: 0 };
let hudNextMs = 0;

function diag(event, detail) {
  // Controlled diagnostics: only discrete events, never per frame.
  const msg = Object.assign({ type: 'diag', event }, detail || {});
  console.log('[diag]', event, detail || '');
  if (bridge) bridge.post(msg);
}

async function boot() {
  Cesium.Ion.defaultAccessToken = undefined;     // no Cesium ion, ever
  setDiag(diag);

  // The globe starts immediately on the WGS84 ellipsoid with the bundled NaturalEarthII
  // imagery (offline, never black). Detail imagery and real terrain are added as soon as
  // their sources answer - the map never waits for telemetry or for the network.
  viewer = new Cesium.Viewer('cesiumContainer', {
    terrainProvider: new Cesium.EllipsoidTerrainProvider(),
    baseLayer: await baseLayer(),
    animation: false, timeline: false, geocoder: false,
    homeButton: false, sceneModePicker: false, baseLayerPicker: false,
    navigationHelpButton: false, fullscreenButton: false, infoBox: false,
    selectionIndicator: false, shouldAnimate: true,
    contextOptions: { webgl: { powerPreference: 'high-performance' } },
  });

  const scene = viewer.scene;
  scene.globe.depthTestAgainstTerrain = true;
  scene.logarithmicDepthBuffer = true;
  scene.globe.enableLighting = false;
  scene.globe.showGroundAtmosphere = true;
  scene.globe.maximumScreenSpaceError = 1.6;     // sharper terrain/imagery close to the aircraft
  scene.globe.tileCacheSize = 400;
  scene.fog.enabled = true;
  scene.skyAtmosphere.show = true;
  viewer.cesiumWidget.creditContainer.style.display = 'none';   // attribution shown in #credits instead

  bridge = new Bridge();
  bridge.onCommand = onCommand;
  bridge.start();

  const gpu = reportRenderer(scene);
  diag('map-init', { cesium: Cesium.VERSION, mode: CFG.MAP.mode, base: CFG.MAP.baseImagery,
    runtime: 'local (https://mp3d.invalid/cesium)' });

  addDetailImagery(viewer).then(updateCredits).catch((e) => diag('imagery-error', { message: String(e) }));
  loadTerrain().then(({ provider, sampler }) => {
    if (!(provider instanceof Cesium.EllipsoidTerrainProvider)) viewer.terrainProvider = provider;
    ground.sampler = sampler; ground.home = null; ground.homeKey = ''; ground.gen++;
    groundFloorReset();
    updateCredits();
  }).catch((e) => diag('terrain-error', { message: String(e) }));

  vehicle = await new Vehicle(viewer).load();
  diag('model', { url: CFG.MODEL.url, nodesBound: vehicle.boundNodeCount, missing: vehicle.missingNodes,
    rotors: vehicle.rotorNodes, pusher: vehicle.pusher.node || 'NOT FOUND' });
  diag('motor-map', { frame: vehicle.layout && vehicle.layout.frame, map: vehicle.describeMapping() });

  rig = new CameraRig(viewer);
  rig.onEvent = diag;
  rig.setMode(CFG.CAMERA.defaultMode);
  visibility = new Visibility(viewer);
  visibility.setMode(CFG.VISIBILITY.mode);

  bridge.onPose = (s) => { s.q = vehicle.toModelQuat(s.att.y, s.att.p, s.att.r); };

  devMode = !bridge.connected;
  if (devMode) {
    document.getElementById('devbadge').style.display = 'block';
    onCommand({ type: 'setHome', lat: SIM_HOME.lat, lon: SIM_HOME.lon, msl: SIM_HOME.msl });
    onCommand(Object.assign({ type: 'motorLayout' }, SIM_LAYOUT));
  }

  window.addEventListener('error', (e) => bridge.post({ type: 'error', message: String(e.message) }));
  window.addEventListener('unhandledrejection', (e) => bridge.post({ type: 'error', message: String(e.reason) }));

  // Test hook (headless regression tests only; inert in normal use).
  if (location.search.includes('test')) {
    window.__veh = vehicle; window.__vis = visibility; window.__bridge = bridge; window.__rig = rig;
    window.__ground = ground; window.__map = mapInfo; window.__focus = focus;
  }
  bindKeys();
  bindButtons();

  // Park the aircraft and frame it before the first render, so the panel never opens on an
  // empty globe or a view from space.
  vehicle.setPose(idle.lat, idle.lon, displayHae(idle.lat, idle.lon, 0, null, true), idle.yaw, 0, 0);
  rig.idleView(vehicle);

  viewer.scene.postRender.addEventListener(onFrame);
  hideSplash();

  // Tell the host the renderer is fully up: Cesium running, aircraft.glb loaded and rigged.
  bridge.post({ type: 'ready', cesium: Cesium.VERSION, model: CFG.MODEL.url,
                nodesBound: vehicle.boundNodeCount, gpu });
  console.log('[main] ready, Cesium', Cesium.VERSION);
}

function updateCredits() {
  const el = document.getElementById('credits');
  if (!el) return;
  const where = (on) => on ? 'online' : 'local';
  el.textContent = [...new Set(mapInfo.credits)].join(' · ') +
    `  —  imagery: ${mapInfo.imagery || '-'} (${where(mapInfo.imageryOnline)}), terrain: ${mapInfo.terrain} (${where(mapInfo.terrainOnline)})`;
}

function reportRenderer(scene) {
  let name = 'unknown';
  try {
    const gl = scene.context._gl;
    const dbg = gl.getExtension('WEBGL_debug_renderer_info');
    name = dbg ? gl.getParameter(dbg.UNMASKED_RENDERER_WEBGL) : 'unknown';
    console.log('[gpu]', name);
    if (/swiftshader|software|llvmpipe/i.test(name)) {
      scene.globe.maximumScreenSpaceError = 8;
      document.getElementById('gpuwarn').style.display = 'block';
    }
  } catch (e) { /* non-fatal */ }
  return name;
}

// ----------------------------------------------------------------- altitude

/** Exact DEM height at home (async, once per home / terrain change). null until known. */
function homeGround() {
  if (!home.set) return null;
  const key = ground.gen + ':' + home.lat.toFixed(7) + ',' + home.lon.toFixed(7);
  if (ground.homeKey !== key) {
    ground.homeKey = key; ground.home = null;
    const gen = ground.gen;
    ground.sampler(home.lat, home.lon)
      .then((h) => { if (ground.gen === gen && ground.homeKey === key) { ground.home = h; diag('ground-reference', { homeTerrainM: +h.toFixed(2), provider: mapInfo.terrain }); } })
      .catch((e) => { if (ground.homeKey === key) ground.home = 0; diag('terrain-error', { message: 'home height: ' + e }); });
  }
  return ground.home;
}

function groundFloorReset() { ground.floor = null; ground.floorDem = null; ground.floorDemKey = ''; ground.sampleLogged = false; ground.sampleFailLogged = false; }

/**
 * Terrain height under lat/lon for the "wheels on the ground" floor, smoothed so LOD
 * refinement never makes the aircraft jitter.
 * Source: the exact DEM sample (same data the mesh is built from, fetched async per ~10 m
 * cell). The DRAWN surface (globe.getHeight) is used only when it agrees with the DEM to
 * within 15 m - while coarse tiles are still loading it can be kilometres off (a level-0
 * tile is a chord through the Earth), and the aircraft must not follow that.
 */
function localGround(lat, lon, dt) {
  const key = lat.toFixed(4) + ',' + lon.toFixed(4);          // ~10 m cells
  if (ground.floorDemKey !== key) {
    ground.floorDemKey = key;
    const gen = ground.gen;
    ground.sampler(lat, lon)
      .then((v) => {
        if (gen === ground.gen && ground.floorDemKey === key) ground.floorDem = v;
        if (!ground.sampleLogged) { ground.sampleLogged = true; diag('ground-sample', { lat: +lat.toFixed(6), lon: +lon.toFixed(6), demM: +(+v).toFixed(2), provider: mapInfo.terrain }); }
      })
      .catch((e) => { if (!ground.sampleFailLogged) { ground.sampleFailLogged = true; diag('terrain-error', { message: 'ground sample failed: ' + e }); } });
  }
  const dem = ground.floorDem;
  let h;
  if (dem != null) {
    const drawn = viewer.scene.globe.getHeight(Cesium.Cartographic.fromDegrees(lon, lat));
    h = (drawn !== undefined && Math.abs(drawn - dem) < 15) ? drawn : dem;
  } else if (ground.floor !== null) return ground.floor;
  else h = ground.home != null ? ground.home : 0;
  if (ground.floor === null || Math.abs(h - ground.floor) > 25) ground.floor = h;     // first value / new area: snap
  else ground.floor += (h - ground.floor) * (1 - Math.exp(-(dt || 0.016) * 6));
  return ground.floor;
}

/**
 * Telemetry altitude -> Cesium height. See config.js ALTITUDE. Never mixes AMSL with
 * ellipsoid heights, never draws the aircraft under the terrain it is flying over.
 */
function displayHae(lat, lon, rel, msl, onGround, dt) {
  const floorTerrain = localGround(lat, lon, dt);
  const hg = homeGround();
  const base = hg != null ? hg : floorTerrain;
  let h;
  if (CFG.ALTITUDE.mode === 'msl' && msl !== null && msl !== undefined) h = msl + CFG.ALTITUDE.geoidUndulationM;
  else h = base + (rel || 0);
  const floor = floorTerrain + CFG.MODEL.groundOffset;
  return (onGround || h < floor) ? floor : h;
}

// ----------------------------------------------------------------- frame

function lerp(a, b, f) { return a + (b - a) * f; }
function lerpAngle(a, b, f) {
  let d = ((b - a + Math.PI) % (Math.PI * 2)) - Math.PI;
  if (d < -Math.PI) d += Math.PI * 2;
  return a + d * f;
}
function num(x, d) { return (x === null || x === undefined || Number.isNaN(x)) ? d : x; }

function onFrame() {
  const now = performance.now();
  const rawDt = Math.min((now - lastFrameMs) / 1000.0, 1.0);   // real elapsed time (rotor dynamics)
  const dt = Math.min(rawDt, 0.1);                               // clamped (camera / smoothing)
  lastFrameMs = now;
  stats.frames++;

  if (devMode && now - lastSynthMs >= 50) {          // browser dev mode: 20 Hz synthetic feed
    lastSynthMs = now;
    bridge.injectPose(syntheticPose(Date.now()));
  }

  const br = bridge.bracket(now);
  let status, level;
  const live = br ? bridge.isLive() : false;
  if (focus.lastLive !== null && focus.lastLive && !live && br) diag('telemetry-lost', { ageMs: Math.round(bridge.ageMs()) });
  if (focus.lastLive === false && live) diag('telemetry-resumed', {});
  if (br) focus.lastLive = live;

  if (!br) {
    // Renderer running, no vehicle seen yet: aircraft parked, rotors still.
    level = 0;
    vehicle.setStale(0);
    vehicle.setPose(idle.lat, idle.lon, displayHae(idle.lat, idle.lon, 0, null, true, dt), idle.yaw, 0, 0);
    vehicle.updateRotors(rawDt, null, 0, 0, false);
    vehicle.updateControls(0, 0, 0);
    status = bridge.link.connected ? 'LINK OPEN — WAITING FOR VEHICLE' : 'NO VEHICLE CONNECTED';
    updateHud(null, status, level, now);
  } else {
    const age = bridge.ageMs();
    level = !live ? 2 : (age > CFG.SMOOTH.predictedAfterMs ? 1 : 0);
    vehicle.setStale(level);

    const { a, b, f } = br;
    const st = b.st || {};
    const fix = b.pos.fix !== false && a.pos.fix !== false;
    const lat = fix ? lerp(a.pos.lat, b.pos.lat, f) : idle.lat;
    const lon = fix ? lerp(a.pos.lon, b.pos.lon, f) : idle.lon;
    const rel = lerp(num(a.pos.rel, 0), num(b.pos.rel, 0), f);
    const msl = (a.pos.msl == null || b.pos.msl == null) ? null : lerp(a.pos.msl, b.pos.msl, f);
    const onGround = st.landed === 'ON_GROUND';
    const hae = displayHae(lat, lon, rel, msl, onGround, dt);

    if (!a.q) a.q = vehicle.toModelQuat(a.att.y, a.att.p, a.att.r);
    if (!b.q) b.q = vehicle.toModelQuat(b.att.y, b.att.p, b.att.r);
    Cesium.Quaternion.slerp(a.q, b.q, f, qScratch);   // shortest-path attitude interpolation
    const yaw = lerpAngle(a.att.y, b.att.y, f);
    const pitch = lerp(a.att.p, b.att.p, f);
    const roll = lerp(a.att.r, b.att.r, f);
    vehicle.setPoseQ(lat, lon, hae, qScratch, yaw, pitch, roll);

    firstTelemetryEvents(b, fix, live, lat, lon);

    // Motors: latest known outputs, animated every frame (no dependency on packet timing).
    // Outputs are NOT interpolated: a motor test is a step, and must look like one.
    const A = a.act || {}, B = b.act || {};
    const feathered = st.vtol === 'FW';
    const motorOut = motorOutputs(b);
    const pushOut = (b.pp && b.pp.o != null) ? b.pp.o : lerp(num(A.push, 0), num(B.push, 0), f);
    // When telemetry is lost the aircraft is frozen - propellers included.
    vehicle.updateRotors(level === 2 ? 0 : rawDt, motorOut, lerp(num(A.lift, 0), num(B.lift, 0), f), pushOut, feathered);
    vehicle.updateControls(lerp(num(A.ail, 0), num(B.ail, 0), f), lerp(num(A.elev, 0), num(B.elev, 0), f),
      lerp(num(A.rud, 0), num(B.rud, 0), f));

    status = level === 0 ? (devMode ? 'SYNTHETIC FLIGHT' : 'LIVE')
      : level === 1 ? `LIVE (last update ${(age / 1000).toFixed(1)} s ago)`
        : `TELEMETRY LOST — showing last known state (${(age / 1000).toFixed(0)} s)`;
    if (!fix) status += ' · NO GPS FIX (attitude only)';
    updateHud({ st, rel, yaw, b, hae, agl: hae - (ground.floor ?? hae) - CFG.MODEL.groundOffset, motorOut }, status, level, now);
  }

  visibility.update(vehicle.position);
  rig.update(vehicle, dt);

  if (now - stats.since > 30000) {
    stats.fps = stats.frames * 1000 / (now - stats.since);
    bridge.post({ type: 'stats', fps: +stats.fps.toFixed(1), delayMs: bridge.delayMs | 0,
                  intervalMs: bridge.intervalMs | 0, buffered: bridge.buffer.length,
                  imageryErrors: mapInfo.imageryErrors,
                  aircraftH: +Cesium.Cartographic.fromCartesian(vehicle.position).height.toFixed(1),
                  groundFloor: ground.floor == null ? null : +ground.floor.toFixed(1),
                  cameraH: +viewer.scene.camera.positionCartographic.height.toFixed(1),
                  camera: rig.mode + '/' + rig.state });
    stats.frames = 0; stats.since = now;
  }
}

/** { motorNumber: output 0..1 } from the pose, or null if the host has no per-motor outputs. */
function motorOutputs(b) {
  if (!b.mot || !b.mot.length) return null;
  if (b._mo) return b._mo;
  const m = {};
  for (const x of b.mot) m[x.n] = x.o == null ? 0 : x.o;
  b._mo = m;
  logMotorChanges(b.mot);
  return m;
}

/** Diagnostic line only when a motor starts or stops (hysteresis), never per frame. */
function logMotorChanges(mot) {
  for (const x of mot) {
    const was = !!motorLog.active[x.n];
    const on = was ? x.o > 0.02 : x.o > 0.04;
    if (on !== was) {
      motorLog.active[x.n] = on;
      diag('motor-output', { motor: x.n, channel: x.ch, pwm: x.pwm, output: +(+x.o).toFixed(3),
        state: on ? 'running' : 'stopped', rotorNode: vehicle.motorToNode[x.n] || 'unmapped' });
    }
  }
}

/** First telemetry / first GPS fix / auto-focus - each fires once (see config CAMERA.focus). */
function firstTelemetryEvents(b, fix, live, lat, lon) {
  if (!focus.firstPose) {
    focus.firstPose = true;
    diag('first-telemetry', { mode: b.st && b.st.mode, armed: b.st && b.st.armed, fix,
      motors: b.mot ? b.mot.length : 0, pusher: b.pp ? 'SERVO' + b.pp.ch : 'n/a' });
  }
  if (!fix || !(live || devMode)) return;
  const here = Cesium.Cartographic.fromDegrees(lon, lat);
  if (!focus.firstFix) {
    focus.firstFix = true;
    diag('first-position', { lat: +lat.toFixed(7), lon: +lon.toFixed(7), rel: b.pos.rel, msl: b.pos.msl });
  }
  let jumped = false;
  if (focus.lastFixPos) {
    const d = new Cesium.EllipsoidGeodesic(focus.lastFixPos, here).surfaceDistance;
    jumped = d > CFG.CAMERA.focus.refocusIfJumpM;
  }
  focus.lastFixPos = here;
  if (!focus.focused || jumped) {
    focus.focused = true;
    rig.focus(vehicle, jumped ? 'vehicle reappeared elsewhere' : 'first live position');
  }
}

// ----------------------------------------------------------------- commands

function onCommand(msg) {
  switch (msg.type) {
    case 'setCamera': rig.setMode(msg.mode); refreshCamBar(); break;
    case 'setVisibility': visibility.setMode(msg.mode); break;
    case 'setHome': {
      home.set = true; home.lat = msg.lat; home.lon = msg.lon; home.msl = msg.msl || 0;
      placeObserver(msg.lat, msg.lon);
      break;
    }
    case 'idlePose':
      idle.lat = msg.lat; idle.lon = msg.lon; idle.yaw = msg.y || 0;
      if (!home.set) placeObserver(msg.lat, msg.lon);
      if (!bridge.everPosed && vehicle && rig) {         // re-frame the parked aircraft at its new spot
        vehicle.setPose(idle.lat, idle.lon, displayHae(idle.lat, idle.lon, 0, null, true), idle.yaw, 0, 0);
        rig.idleView(vehicle);
      }
      break;
    case 'motorLayout':
      if (vehicle) {
        vehicle.setMotorLayout(msg);
        diag('motor-map', { frame: msg.frame, source: msg.src, map: vehicle.describeMapping() });
      }
      break;
    case 'recenter':
      if (rig.mode === 'free' || rig.mode === 'cockpit' || rig.mode === 'tower') rig.setMode('chase');
      rig.focus(vehicle, 'user re-center');
      break;
    case 'config': Object.assign(CFG.ATTITUDE, msg.attitude || {}); break;
    case 'reset': rig.setMode(CFG.CAMERA.defaultMode); break;
  }
}

/** Tower / VLOS observer 2 m above the terrain at home (updated when the DEM answers). */
function placeObserver(lat, lon) {
  const set = (h) => {
    const obs = Cesium.Cartesian3.fromDegrees(lon, lat, h + 2.0);
    rig.setObserver(obs); visibility.setObserver(obs);
  };
  set(ground.home != null ? ground.home : 0);
  ground.sampler(lat, lon).then(set).catch(() => {});
}

function bindButtons() {
  const bar = document.getElementById('cambar');
  if (!bar) return;
  bar.addEventListener('click', (e) => {
    const b = e.target.closest('button');
    if (!b) return;
    if (b.dataset.cmd === 'recenter') onCommand({ type: 'recenter' });
    else if (b.dataset.mode) {
      rig.setMode(b.dataset.mode);
      bridge.post({ type: 'cameraChanged', mode: b.dataset.mode });
    }
    refreshCamBar();
  });
  refreshCamBar();
}

function refreshCamBar() {
  const bar = document.getElementById('cambar');
  if (!bar) return;
  for (const b of bar.querySelectorAll('button[data-mode]')) b.classList.toggle('on', b.dataset.mode === rig.mode);
}

function bindKeys() {
  const modes = { '1': 'chase', '2': 'cockpit', '3': 'orbit', '4': 'tower', '5': 'free' };
  window.addEventListener('keydown', (e) => {
    if (modes[e.key]) { rig.setMode(modes[e.key]); refreshCamBar(); }
    if (e.key.toLowerCase() === 'r') onCommand({ type: 'recenter' });
    if (e.key.toLowerCase() === 'c') toggleCalibration();
  });
}

let calibOn = false;
function toggleCalibration() {
  calibOn = !calibOn;
  document.getElementById('calib').style.display = calibOn ? 'block' : 'none';
  document.getElementById('modes').style.display = calibOn ? 'block' : 'none';
}

function updateHud(p, status, level, now) {
  if (now < hudNextMs) return;         // 10 Hz is plenty for text
  hudNextMs = now + 100;
  const el = document.getElementById('status');
  el.textContent = status;
  el.className = 'panel lvl' + (p ? level : 'idle');
  const hud = document.getElementById('hud');
  if (!p) { hud.style.display = 'none'; return; }
  hud.style.display = 'block';
  const st = p.st, b = p.b;
  hud.textContent =
    `${((p.yaw / D2R) + 360) % 360 | 0}°  rel ${p.rel.toFixed(1)} m  AGL ${Math.max(0, p.agl).toFixed(1)} m  ` +
    `${st.mode || '-'}  ${st.armed ? 'ARMED' : 'DISARMED'}  ${(st.phase || '').replace(/_/g, ' ')}  ` +
    `gs ${num(b.air && b.air.gs, 0).toFixed(1)} m/s  vs ${num(b.air && b.air.vs, 0).toFixed(1)} m/s`;

  const mEl = document.getElementById('motors');
  if (b.mot && b.mot.length) {
    mEl.style.display = 'block';
    const nodeShort = { rotor_fl: 'FL', rotor_fr: 'FR', rotor_rl: 'RL', rotor_rr: 'RR' };
    const rows = b.mot.map((x) => {
      const pct = Math.round(Math.max(0, Math.min(1, x.o || 0)) * 100);
      return `<div class="mrow${pct > 3 ? ' on' : ''}"><span>M${x.n}</span><span>${nodeShort[vehicle.motorToNode[x.n]] || '?'}</span>` +
        `<span>S${x.ch}</span><span class="bar"><i style="width:${pct}%"></i></span><span>${x.pwm | 0}µs</span></div>`;
    });
    if (b.pp) {
      const pct = Math.round(Math.max(0, Math.min(1, b.pp.o || 0)) * 100);
      rows.push(`<div class="mrow${pct > 3 ? ' on' : ''}"><span>PUSH</span><span></span><span>S${b.pp.ch}</span>` +
        `<span class="bar"><i style="width:${pct}%"></i></span><span>${b.pp.pwm | 0}µs</span></div>`);
    }
    mEl.innerHTML = rows.join('') + '<div class="mnote">bar = servo output (PWM), not RPM</div>';
  } else if (mEl) mEl.style.display = 'none';

  if (calibOn) {
    const map = vehicle.describeMapping().map((m) => `M${m.motor}(${m.test})→${m.node} ${m.dir}`).join('  ');
    document.getElementById('calib').textContent =
      `CALIBRATION\n` +
      `heading ${(b.att.y / D2R).toFixed(1)}°  pitch ${(b.att.p / D2R).toFixed(1)}°  roll ${(b.att.r / D2R).toFixed(1)}°\n` +
      `vtol ${st.vtol}  landed ${st.landed}  source ${st.src || '-'}\n` +
      `Positive pitch = nose UP. Positive roll = RIGHT wing DOWN.\n` +
      `height ${p.hae.toFixed(1)} m (ellipsoid)  ground ${ground.floor != null ? ground.floor.toFixed(1) : '-'}  home ground ${ground.home != null ? ground.home.toFixed(1) : '-'}\n` +
      `terrain ${mapInfo.terrain} (${mapInfo.terrainDatum})  imagery ${mapInfo.imagery}  camera ${rig.mode}/${rig.state}\n` +
      `motors: ${map}\n` +
      `interp delay ${bridge.delayMs | 0} ms, sample interval ${bridge.intervalMs | 0} ms`;
  }
}

function hideSplash() {
  const s = document.getElementById('splash');
  if (s) s.style.display = 'none';
}

boot().catch((e) => {
  console.error(e);
  const s = document.getElementById('splash');
  if (s) s.textContent = 'Failed to start: ' + e.message;
  try { new Bridge().post({ type: 'error', message: 'boot failed: ' + e.message }); } catch (x) { }
});
