# Third-party notices

## Included in this repository

| Component | Version | Licence | Location |
|---|---|---|---|
| [CesiumJS](https://github.com/CesiumGS/cesium) | 1.145 | Apache-2.0, with third-party parts under their own licences | `src/Mp3DVis.Render.Web/web/cesium/` |

The CesiumJS files are the unmodified `Build/Cesium` folder of the official 1.145 release. The full licence
text, including Cesium's own third-party notices, is in `src/Mp3DVis.Render.Web/web/cesium/LICENSE.md`.

## Downloaded by the build

| Component | Version | Source |
|---|---|---|
| Microsoft.Web.WebView2 | 1.0.2792.45 | NuGet, under Microsoft's licence for that package |

## Needed on the PC, not included

| Component | Licence |
|---|---|
| [Mission Planner](https://github.com/ArduPilot/MissionPlanner) | GPL-3.0 |

## Online map services used at run time

The plugin requests these from the user's PC. No tiles are stored in this repository. Each service has its
own terms of use, which you should check before commercial use or redistribution.

| Service | Used for |
|---|---|
| Esri World Imagery | Satellite imagery |
| Terrain Tiles on AWS Open Data (Mapzen / Tilezen, Terrarium format) | Terrain height |

The attribution line shown in the 3D panel must stay visible.
