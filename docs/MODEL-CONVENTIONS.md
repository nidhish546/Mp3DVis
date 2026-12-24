# aircraft.glb: model conventions

What the renderer expects from the aircraft model. To use a different model, keep these conventions or change the
matching values in `src/Mp3DVis.Render.Web/web/app/config.js`, which is the only file that encodes them.

## Axes and units

| Item | Value |
|---|---|
| Format | Binary glTF 2.0 (`.glb`), no textures, no animation clips |
| Forward (nose) | -Z |
| Up | +Y |
| Right wing | +X |
| Units | Metres, 1:1 |
| Origin | Centre of gravity, at the wing quarter-chord |

## Attitude in Cesium

These offsets were measured by reading node positions back from CesiumJS 1.145:

| Setting in `CFG.ATTITUDE` | Value |
|---|---|
| `headingOffsetDeg` | 90 |
| `invertPitch` | true |
| `invertRoll` | true |

With them, yaw 0 points the nose north and yaw 90 points it east, positive pitch raises the nose, and positive roll
lowers the right wing. If a new model is oriented differently, change these values only, never the code that uses them.

## Dimensions

| Item | Value |
|---|---|
| Wingspan | 3.000 m |
| Fuselage length | 1.380 m |
| Height, wheels to fin top | 0.516 m |
| Lift rotor diameter | 0.480 m |
| Pusher propeller diameter | 0.375 m |
| Boom spacing | 0.870 m |
| Origin to wheel contact (`CFG.MODEL.groundOffset`) | 0.1949 m |

`groundOffset` is what makes a parked aircraft stand on its wheels, so update it if the model changes.

## Moving parts

Rotor nodes have their origin at the hub, and control surfaces have theirs on the hinge line.

| Node | Axis | Driven by |
|---|---|---|
| `rotor_fl`, `rotor_fr`, `rotor_rl`, `rotor_rr` | Y | The servo output of the matching motor |
| `prop_pusher` | Z | The throttle servo output |
| `aileron_l`, `aileron_r`, `elevator` | X | Estimated from attitude, visual only |
| `rudder_l`, `rudder_r` | Y | Not driven by live telemetry yet |
| `gimbal_yaw`, `gimbal_pitch` | Y, X | Not driven by live telemetry yet |

Each rotor has two children: `<name>_blades`, shown when it is slow or stopped, and `<name>_disc`, shown when it is fast.

Rotor spin directions come from the vehicle's frame at run time, not from the model. The `sense` values in
`assets/aircraft.json` are from when the model was authored and the plugin does not use them.

To list what is inside a model:

```bat
python tools\inspect_glb.py assets\aircraft.glb
```
