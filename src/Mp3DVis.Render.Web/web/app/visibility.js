/*
 * visibility.js - VLOS / BVLOS presentation layer.
 *
 * A separate screen-space post-process stage: it never touches terrain/imagery tiles,
 * the telemetry bridge or the vehicle. Terrain farther than VLOS radius from the
 * OBSERVER (home / pilot position - not the camera) is blurred and hazed; the aircraft
 * itself is always kept sharp.
 *
 *   vlos  - stage disabled, map clear
 *   bvlos - terrain beyond the VLOS radius is obscured
 *   auto  - like bvlos, but only while the aircraft itself is beyond the VLOS radius
 */

const FS = `
uniform sampler2D colorTexture;
uniform sampler2D depthTexture;
uniform vec3 u_observerEC;
uniform vec3 u_vehicleEC;
uniform float u_radius;
uniform float u_feather;
uniform float u_blurPx;
uniform float u_keepVehicle;
in vec2 v_textureCoordinates;

void main() {
  vec4 color = texture(colorTexture, v_textureCoordinates);
  float depth = czm_readDepth(depthTexture, v_textureCoordinates);
  if (depth >= 1.0) { out_FragColor = color; return; }          // sky
  vec4 ec = czm_windowToEyeCoordinates(gl_FragCoord.xy, depth);
  vec3 p = ec.xyz / ec.w;
  float amt = smoothstep(u_radius, u_radius + u_feather, distance(p, u_observerEC));
  amt *= step(u_keepVehicle, distance(p, u_vehicleEC));
  if (amt < 0.002) { out_FragColor = color; return; }
  vec2 px = (u_blurPx * amt) / czm_viewport.zw;
  vec4 acc = vec4(0.0);
  for (int i = -3; i <= 3; i++)
    for (int j = -3; j <= 3; j++)
      acc += texture(colorTexture, v_textureCoordinates + vec2(float(i), float(j)) * px * 2.0);
  acc /= 49.0;
  vec3 hazed = mix(acc.rgb, vec3(0.62, 0.67, 0.73), 0.45 * amt);
  out_FragColor = vec4(mix(color.rgb, hazed, amt), color.a);
}`;

export class Visibility {
  constructor(viewer) {
    this.viewer = viewer;
    this.mode = window.CFG.VISIBILITY.mode;
    this.observer = null;                  // Cartesian3 (world)
    this.vehiclePos = new Cesium.Cartesian3();
    this._obsEC = new Cesium.Cartesian3();
    this._vehEC = new Cesium.Cartesian3();
    const V = window.CFG.VISIBILITY;
    const self = this;
    this.stage = new Cesium.PostProcessStage({
      name: 'mp3d_bvlos',
      fragmentShader: FS,
      uniforms: {
        u_observerEC: () => self._toEC(self.observer || self.vehiclePos, self._obsEC),
        u_vehicleEC: () => self._toEC(self.vehiclePos, self._vehEC),
        u_radius: () => V.vlosRadiusM,
        u_feather: () => V.featherM,
        u_blurPx: () => V.blurPx,
        u_keepVehicle: () => V.keepVehicleM,
      },
    });
    this.stage.enabled = false;
    viewer.scene.postProcessStages.add(this.stage);
    this.badge = document.getElementById('visbadge');
  }

  _toEC(world, result) {
    return Cesium.Matrix4.multiplyByPoint(this.viewer.scene.camera.viewMatrix, world, result);
  }

  setMode(mode) {
    if (!['vlos', 'bvlos', 'auto'].includes(mode)) return;
    this.mode = mode;
    console.log('[visibility] mode', mode);
  }

  setObserver(cartesian) { this.observer = cartesian; }

  /** Per frame: decide whether the stage is active. */
  update(vehiclePosition) {
    Cesium.Cartesian3.clone(vehiclePosition, this.vehiclePos);
    let on = false;
    if (this.mode === 'bvlos') on = true;
    else if (this.mode === 'auto' && this.observer) {
      on = Cesium.Cartesian3.distance(this.observer, vehiclePosition) > window.CFG.VISIBILITY.vlosRadiusM;
    }
    if (on !== this.stage.enabled) {
      this.stage.enabled = on;
      if (this.badge) {
        this.badge.style.display = on ? 'block' : 'none';
        this.badge.textContent = `BVLOS — terrain beyond ${window.CFG.VISIBILITY.vlosRadiusM | 0} m obscured`;
      }
    }
  }
}
