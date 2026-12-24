/*
 * config.js - THE ONLY FILE THAT ENCODES MODEL CONVENTIONS.
 *
 * Every value here comes from assets/aircraft.json + MODEL-CONVENTIONS.md.
 * If you rebuild the model at a different span, update MODEL.groundOffset and
 * MODEL.span from the regenerated aircraft.json - nothing else changes.
 *
 * Do not hard-code any of these numbers anywhere else in the codebase.
 */
window.CFG = {

  // ---- model asset -------------------------------------------------------
  MODEL: {
    url: 'assets/aircraft.glb',

    // aircraft.json -> span_m
    span: 3.0,

    // aircraft.json -> ground_offset_m
    // Distance from the model origin (CG) down to the wheel contact patch.
    // A parked aircraft is drawn at terrainHeight + groundOffset so the gear
    // sits ON the surface instead of sinking into it.
    groundOffset: 0.1949,

    // Keeps a 3 m aircraft visible when the camera is hundreds of metres away.
    // Set to 0 for true-to-scale rendering (correct, but the aircraft becomes
    // a few pixels at range). 64 is a good compromise for a chase camera.
    minimumPixelSize: 64,
    maximumScale: 20000,
    scale: 1.0,
  },

  // ---- ATTITUDE CALIBRATION ---------------------------------------------
  // MEASURED, not assumed (Cesium 1.145, this aircraft.glb, 2026-09-18): the model's
  // world-space node positions were read back from Cesium in a headless test
  // (tools/attitude_test) for a sweep of yaw/pitch/roll. With all offsets at zero the
  // nose (gimbal node) pointed WEST at heading 0, and positive pitch/roll moved the
  // TAIL up / LEFT wing down - i.e. Cesium treats model +X as forward, while this
  // model's nose is -X after the glTF Y-up conversion.
  // The values below were verified to give, in the local East-North-Up frame:
  //   yaw 0 -> nose North, yaw 90 -> nose East (clockwise from above)
  //   pitch +20 -> nose UP,  roll +30 -> RIGHT wing DOWN   (MAVLink conventions)
  // Change them only together with that test.
  ATTITUDE: {
    headingOffsetDeg: 90.0,
    pitchOffsetDeg: 0.0,
    rollOffsetDeg: 0.0,
    invertPitch: true,
    invertRoll: true,
    invertHeading: false,
  },

  // ---- altitude ------------------------------------------------------------
  // Telemetry carries msl (AMSL), rel (above HOME) and agl (above terrain, only with
  // TERRAIN_REPORT). None of them is a Cesium ellipsoid height, so the renderer anchors
  // the aircraft to the terrain it is actually drawing:
  //   'relative' (default): h = terrainHeight(home) + rel
  //       - on the ground at home the wheels sit on the drawn surface;
  //       - elsewhere the height above the drawn terrain = rel - (terrain(pos) - terrain(home))
  //         = true AGL (as far as the DEM is right). No datum mixing at all.
  //   'msl': h = msl + geoidUndulationM. With the Terrarium DEM (heights are MSL) use
  //       geoidUndulationM = 0; with an ellipsoidal quantized-mesh pack use N at your site.
  // In both modes the aircraft is never drawn below the terrain under it (+ gear height),
  // and when the autopilot reports ON_GROUND it is placed exactly on the drawn surface.
  ALTITUDE: {
    mode: 'relative',
    geoidUndulationM: 0.0,
  },

  // Where the aircraft is parked before any vehicle has been seen. The plugin
  // replaces this with the last known vehicle position (persisted in MP config).
  IDLE: { lat: 12.97160, lon: 77.59460, yawDeg: 0 },

  // ---- animated node names ----------------------------------------------
  // These are the literal node names inside aircraft.glb. Verified present by
  // tools/inspect_glb.py.
  NODES: {
    liftRotors: ['rotor_fl', 'rotor_fr', 'rotor_rl', 'rotor_rr'],
    // Fallback rotation sense per rotor (+1 = CCW seen from above, -1 = CW), used ONLY
    // until the ArduPilot motor layout is known. Once Mission Planner reports
    // Q_FRAME_CLASS/Q_FRAME_TYPE the direction comes from APMotorLayout.json (see MOTORS).
    // Defaults = ArduPilot QUAD/X (Motor1 FR CCW, Motor2 RL CCW, Motor3 FL CW, Motor4 RR CW).
    liftRotorSense: { rotor_fl: -1, rotor_fr: +1, rotor_rl: +1, rotor_rr: -1 },
    pusher: 'prop_pusher',

    // Each rotor node has two children: discrete blades, and a translucent
    // swept disc. We show one or the other by RPM.
    bladesSuffix: '_blades',
    discSuffix: '_disc',

    controls: {
      aileronL: 'aileron_l',
      aileronR: 'aileron_r',
      elevator: 'elevator',
      rudderL: 'rudder_l',
      rudderR: 'rudder_r',
    },
    gimbalYaw: 'gimbal_yaw',
    gimbalPitch: 'gimbal_pitch',
  },

  // ---- rotor spin axes (in glTF/model space, NOT world space) ------------
  // Cesium's ModelNode.matrix operates in the original glTF node frame, so
  // these stay in the authored convention: +Y is aircraft up, +Z is aft.
  SPIN: {
    liftAxis: 'y',       // lift rotors spin about aircraft up
    pusherAxis: 'z',     // pusher spins about the fore-aft axis
    // Above this angular rate the blades are replaced by the swept disc.
    // Below it, discrete blades are drawn. Prevents propeller strobing.
    discThresholdRadPerSec: 50.0,
    // VISUALISED rotor speed - NOT physical RPM. Telemetry carries PWM (SERVO_OUTPUT_RAW),
    // not RPM; real RPM would also alias badly at 60 fps. The normalised output 0..1
    // ((pwm - min) / (max - min)) is mapped to a "reads as" spin rate:
    //   output <= outputDeadband        -> stopped
    //   otherwise rate = minVisible + (max - minVisible) * output
    liftMaxRadPerSec: 210.0,
    pusherMaxRadPerSec: 260.0,
    minVisibleRadPerSec: 8.0,       // a 5 % motor test must still visibly turn
    outputDeadband: 0.02,
    spinUpSec: 0.25,                // first-order spin-up / spin-down time constants
    spinDownSec: 0.35,             // short, so sequential motor tests never overlap visually
    // Feather angle for stopped lift rotors in fixed-wing cruise (radians).
    featherAngle: Math.PI / 2,
  },

  // ---- control surface travel (radians at full deflection) ---------------
  CONTROLS: {
    aileronMax: 0.49,     // 28 deg
    elevatorMax: 0.44,    // 25 deg
    rudderMax: 0.44,      // 25 deg
  },

  // ---- MAP: imagery + terrain providers ------------------------------------
  // Three separate things, deliberately not conflated:
  //   Cesium runtime  -> ALWAYS local (web/cesium, served from https://mp3d.invalid/)
  //   imagery         -> local or online, chosen below
  //   terrain         -> local or online, chosen below
  // No Cesium ion token is used anywhere.
  //
  //   mode 'auto'    : use a local pack if one exists, otherwise the online sources,
  //                    and ALWAYS keep the bundled NaturalEarthII globe underneath so the
  //                    world is never black (it is low-res: ~1 km/px at best).
  //   mode 'online'  : online sources only (+ NaturalEarthII underneath).
  //   mode 'offline' : never touch the network: local pack if present, else NaturalEarthII
  //                    imagery on the flat WGS84 ellipsoid.
  MAP: {
    mode: 'auto',
    imagery: 'esri-world-imagery',     // key in IMAGERY_SOURCES
    terrain: 'terrarium',              // key in TERRAIN_SOURCES
    localImagery: 'local-pack',        // used first in 'auto'/'offline' when present
    localTerrain: 'local-pack',
    baseImagery: 'natural-earth',      // bundled with Cesium, always offline
    // milliseconds to wait for the online terrain probe before falling back
    probeTimeoutMs: 6000,
  },

  IMAGERY_SOURCES: {
    // ONLINE. Esri World Imagery tiles (no key needed for display; attribution required).
    'esri-world-imagery': {
      kind: 'xyz', online: true,
      url: 'https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}',
      maximumLevel: 19,
      credit: 'Imagery © Esri, Maxar, Earthstar Geographics, and the GIS User Community',
    },
    // ONLINE. OpenStreetMap standard tiles (road map; heavy use is against the OSM tile policy).
    'osm': {
      kind: 'xyz', online: true,
      url: 'https://tile.openstreetmap.org/{z}/{x}/{y}.png',
      maximumLevel: 19,
      credit: '© OpenStreetMap contributors',
    },
    // OFFLINE. Your own XYZ tile tree (gdal2tiles --xyz), in web/packs/default/imagery.
    'local-pack': {
      kind: 'xyz', online: false,
      url: 'packs/default/imagery/{z}/{x}/{y}.jpg',
      probe: 'packs/default/imagery/0/0/0.jpg',
      maximumLevel: 16,
      credit: 'Local imagery pack',
    },
    // OFFLINE. Bundled with CesiumJS (Assets/Textures/NaturalEarthII), whole globe, levels 0-2.
    'natural-earth': {
      kind: 'tms', online: false,
      url: 'cesium/Assets/Textures/NaturalEarthII',
      credit: 'Natural Earth II',
    },
  },

  TERRAIN_SOURCES: {
    // ONLINE. AWS Open Data "Terrain Tiles" (Mapzen/Tilezen, Terrarium PNG encoding,
    // global ~30 m SRTM/GMTED/ETOPO blend, heights in metres above MSL). No key.
    'terrarium': {
      kind: 'terrarium', online: true,
      url: 'https://s3.amazonaws.com/elevation-tiles-prod/terrarium/{z}/{x}/{y}.png',
      maxZoom: 15,
      datum: 'MSL',
      credit: 'Terrain Tiles: Mapzen/Tilezen, AWS Open Data (SRTM, GMTED2010, ETOPO1 and others)',
    },
    // OFFLINE. quantized-mesh pack (ctb-tile) in web/packs/default/terrain (needs layer.json).
    'local-pack': {
      kind: 'quantized-mesh', online: false,
      url: 'packs/default/terrain',
      probe: 'packs/default/terrain/layer.json',
      datum: 'ellipsoid',
      credit: 'Local terrain pack',
    },
    // OFFLINE. Smooth WGS84 ellipsoid (no relief).
    'ellipsoid': { kind: 'ellipsoid', online: false, datum: 'ellipsoid', credit: '' },
  },

  // ---- MOTORS: ArduPilot motor number -> GLB rotor node -----------------------
  // The mapping is NOT "servo channel n = rotor n". It is derived, at run time, from:
  //   1. SERVOn_FUNCTION (33..40 = Motor1..8, 82..85 = Motor9..12) -> which output
  //      channel drives which ArduPilot motor number (done in C#);
  //   2. Q_FRAME_CLASS / Q_FRAME_TYPE + Mission Planner's own APMotorLayout.json ->
  //      where that motor sits (roll/pitch factors) and which way it turns (CW/CCW);
  //   3. the rotor node positions read from aircraft.glb -> nearest rotor node.
  // So Mission Planner "Test motor A" (test order 1) spins exactly the rotor whose output
  // channel actually carries PWM. defaultLayout is used only until MP reports the frame.
  MOTORS: {
    defaultLayout: {
      frame: 'QUAD/X (default until the vehicle reports Q_FRAME_CLASS/TYPE)',
      motors: [
        { n: 1, test: 1, rot: 'CCW', roll: -0.5, pitch: 0.5 },
        { n: 2, test: 3, rot: 'CCW', roll: 0.5, pitch: -0.5 },
        { n: 3, test: 4, rot: 'CW', roll: 0.5, pitch: 0.5 },
        { n: 4, test: 2, rot: 'CW', roll: -0.5, pitch: -0.5 },
      ],
    },
    // Force a direction for a node regardless of the layout: { rotor_fl: +1 } (+1 = CCW from above).
    directionOverride: {},
    // Pusher sense (+1 / -1 about the model's fore-aft axis).
    pusherDirection: +1,
  },

  // ---- camera ------------------------------------------------------------
  // Tracking modes (chase, orbit) keep the aircraft as the camera's pivot but leave the
  // mouse fully active: drag = orbit around the aircraft, wheel = zoom. The camera is
  // never reset by telemetry. 'free' releases the aircraft completely.
  CAMERA: {
    defaultMode: 'chase',
    // chase: behind the aircraft, follows its heading (smoothed); user orbit/zoom persist.
    chase: { range: 22.0, pitchDeg: -13.0, headingStiffness: 1.6 },
    // orbit: north-fixed follow (like Google Earth tracking); user orbit/zoom persist.
    orbit: { range: 32.0, pitchDeg: -25.0 },
    // view used before any vehicle is seen: 3/4 view of the parked aircraft
    idle: { range: 18.0, pitchDeg: -14.0, headingOffsetDeg: 35.0 },
    // first live position: fly there once, then settle into the chase view
    focus: { flyDurationSec: 2.5, flyIfFartherThanM: 1500.0, settleSec: 1.5,
             refocusIfJumpM: 1000.0 },
    minZoomM: 5.0,           // camera can never be pushed inside the 3 m aircraft
    cockpit: { eyeForward: 0.62, eyeUp: 0.04, fovDeg: 70 },
    tower: { fovDeg: 28 },
  },

  // ---- telemetry smoothing ----------------------------------------------
  SMOOTH: {
    // The render loop runs at display rate and always INTERPOLATES between two real
    // samples, rendering slightly in the past. The delay adapts to the measured
    // telemetry interval (fast USB link ~60 ms, slow radio link up to maxDelayMs).
    minDelayMs: 60,
    maxDelayMs: 700,
    intervalFactor: 1.6,
    // A gap longer than this resets the buffer (snap instead of a long slide).
    resetGapMs: 2000,
    // Above this age the aircraft is drawn as "predicted", above staleMs it
    // freezes. Never let the visualization keep flying on dead telemetry.
    // Poses are only sent when the state changes (plus a 1 s keep-alive), so allow
    // 2.5 s before calling the data "not recent". Staleness proper comes from the
    // host's link status, not from pose age.
    predictedAfterMs: 2500,
  },

  // ---- VLOS / BVLOS ------------------------------------------------------
  VISIBILITY: {
    mode: 'vlos',           // 'vlos' | 'bvlos' | 'auto'
    vlosRadiusM: 500.0,     // clear radius around the observer (home / pilot)
    featherM: 250.0,        // blur ramps in over this distance
    blurPx: 2.2,            // blur kernel spacing in pixels at full strength
    keepVehicleM: 6.0,      // never obscure the aircraft itself
  },
};
