/*
 * map.js - imagery + terrain provider selection (config.js MAP / *_SOURCES).
 *
 * Why the panel used to be a black grid: config.js had TERRAIN.usePack = false and there
 * is no packs/ folder, so main.js built an EllipsoidTerrainProvider (no relief) and a
 * GridImageryProvider with a #2a3a47 background - a dark, flat, gridded ellipsoid. Nothing
 * was failing; it was simply the only thing configured.
 *
 * Now:
 *   base layer  : NaturalEarthII, bundled with Cesium -> the globe is never black, even offline
 *   imagery     : local XYZ pack if present, else an online XYZ source (Esri World Imagery)
 *   terrain     : local quantized-mesh pack if present, else online Terrarium DEM tiles,
 *                 else the WGS84 ellipsoid
 * The viewer is created immediately with the ellipsoid; the real terrain is swapped in as
 * soon as its source has answered, so the map never waits for the network.
 */

const CFG = window.CFG;

/** Result of the provider selection, for diagnostics and the attribution line. */
export const mapInfo = {
  imagery: null, imageryOnline: false, imageryErrors: 0, imageryOk: 0,
  terrain: 'ellipsoid', terrainOnline: false, terrainDatum: 'ellipsoid',
  terrainState: 'pending', credits: [],
};

let diag = () => {};
export function setDiag(fn) { diag = fn; }

async function exists(url, timeoutMs) {
  try {
    const ctl = new AbortController();
    const t = setTimeout(() => ctl.abort(), timeoutMs || 2500);
    const r = await fetch(url, { method: 'GET', cache: 'no-store', signal: ctl.signal });
    clearTimeout(t);
    return r.ok;
  } catch { return false; }
}

// --------------------------------------------------------------------------- imagery

/** Always-offline base layer: Cesium's bundled NaturalEarthII. */
export async function baseLayer() {
  const src = CFG.IMAGERY_SOURCES[CFG.MAP.baseImagery];
  try {
    const p = await Cesium.TileMapServiceImageryProvider.fromUrl(src.url, {
      fileExtension: 'jpg', credit: src.credit });
    return new Cesium.ImageryLayer(p);
  } catch (e) {
    console.error('[map] NaturalEarthII base failed:', e && e.message);
    diag('imagery', { base: 'solid-colour', error: String(e && e.message) });
    return new Cesium.ImageryLayer(new Cesium.SingleTileImageryProvider({
      url: 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==',
      tileWidth: 1, tileHeight: 1 }));
  }
}

function makeXyz(src) {
  return new Cesium.UrlTemplateImageryProvider({
    url: src.url, maximumLevel: src.maximumLevel,
    credit: new Cesium.Credit(src.credit || ''),
  });
}

/** Adds the detail imagery layer on top of the base layer. Never blocks the map. */
export async function addDetailImagery(viewer) {
  const M = CFG.MAP;
  let key = null;
  if (M.mode !== 'online') {
    const local = CFG.IMAGERY_SOURCES[M.localImagery];
    if (local && await exists(local.probe)) key = M.localImagery;
  }
  if (!key && M.mode !== 'offline') key = M.imagery;
  if (!key) {
    mapInfo.imagery = CFG.MAP.baseImagery;
    diag('imagery', { provider: 'natural-earth', online: false,
      note: 'offline mode and no local imagery pack - low-resolution bundled globe only' });
    return;
  }
  const src = CFG.IMAGERY_SOURCES[key];
  const provider = makeXyz(src);
  mapInfo.imagery = key; mapInfo.imageryOnline = !!src.online;
  if (src.credit) mapInfo.credits.push(src.credit);

  // Report the first failure and the first success only - never per tile.
  provider.errorEvent.addEventListener((err) => {
    mapInfo.imageryErrors++;
    if (mapInfo.imageryErrors === 1 || mapInfo.imageryErrors === 25) {
      diag('imagery-error', { provider: key, errors: mapInfo.imageryErrors,
        message: String((err && err.message) || err),
        note: mapInfo.imageryOnline ? 'online imagery unreachable? NaturalEarthII stays visible underneath' : '' });
    }
  });
  const layer = viewer.imageryLayers.addImageryProvider(provider);
  const onTile = viewer.scene.globe.tileLoadProgressEvent.addEventListener((queued) => {
    if (queued === 0 && mapInfo.imageryOk === 0) { mapInfo.imageryOk = 1; }
  });
  diag('imagery', { provider: key, online: !!src.online, url: src.url, maxLevel: src.maximumLevel });
  return { layer, onTile };
}

// --------------------------------------------------------------------------- terrain

/**
 * Picks and builds the terrain provider. Returns { provider, sampler } where
 * sampler(lat, lon) -> Promise<height> gives the exact DEM height (same numbers the
 * drawn mesh is built from) - used to anchor the aircraft's altitude reference.
 */
export async function loadTerrain() {
  const M = CFG.MAP;
  // 1. local quantized-mesh pack
  if (M.mode !== 'online') {
    const src = CFG.TERRAIN_SOURCES[M.localTerrain];
    if (src && await exists(src.probe)) {
      try {
        const provider = await Cesium.CesiumTerrainProvider.fromUrl(src.url, { requestVertexNormals: true });
        setTerrainInfo(M.localTerrain, src, 'ok');
        return { provider, sampler: meshSampler(provider) };
      } catch (e) {
        diag('terrain-error', { provider: M.localTerrain, message: String(e && e.message) });
      }
    }
  }
  // 2. online DEM
  if (M.mode !== 'offline') {
    const key = M.terrain;
    const src = CFG.TERRAIN_SOURCES[key];
    if (src && src.kind === 'terrarium') {
      const t = new TerrariumTerrain(src);
      const ok = await t.probe(M.probeTimeoutMs);
      if (ok) {
        setTerrainInfo(key, src, 'ok');
        return { provider: t.provider, sampler: (lat, lon) => t.heightAt(lat, lon) };
      }
      diag('terrain-error', { provider: key, message: 'probe tile could not be downloaded',
        note: 'no internet / blocked? falling back to the flat WGS84 ellipsoid' });
    }
  }
  // 3. ellipsoid
  const src = CFG.TERRAIN_SOURCES.ellipsoid;
  setTerrainInfo('ellipsoid', src, 'fallback');
  return { provider: new Cesium.EllipsoidTerrainProvider(), sampler: () => Promise.resolve(0) };
}

function setTerrainInfo(key, src, state) {
  mapInfo.terrain = key; mapInfo.terrainOnline = !!src.online;
  mapInfo.terrainDatum = src.datum; mapInfo.terrainState = state;
  if (src.credit) mapInfo.credits.push(src.credit);
  diag('terrain', { provider: key, online: !!src.online, datum: src.datum, state });
}

function meshSampler(provider) {
  return async (lat, lon) => {
    const r = await Cesium.sampleTerrainMostDetailed(provider, [Cesium.Cartographic.fromDegrees(lon, lat)]);
    return r[0].height || 0;
  };
}

/**
 * Terrarium-encoded DEM tiles (Web-Mercator XYZ PNG, h = R*256 + G + B/256 - 32768) as a
 * Cesium terrain provider. Cesium's heightmap tiles are geographic, so each is resampled
 * (bilinear) from the covering Mercator tiles. Decoded tiles are cached (LRU) and the
 * number of downloads in flight is capped; returning undefined tells Cesium "try again
 * next frame", which is its own built-in throttling contract.
 */
class TerrariumTerrain {
  constructor(src) {
    this.src = src;
    this.maxZoom = src.maxZoom || 15;
    this.cache = new Map();         // "z/x/y" -> Float32Array(256*256) | Promise
    this.maxCache = 160;
    this.inFlight = 0;
    this.maxInFlight = 8;
    this.failures = 0;
    this.W = 33;                    // heightmap samples per tile edge
    const self = this;
    this.provider = new Cesium.CustomHeightmapTerrainProvider({
      width: this.W, height: this.W,
      credit: src.credit,
      callback: (x, y, level) => self._tile(x, y, level),
    });
  }

  async probe(timeoutMs) {
    try {
      const p = this._load(0, 0, 0);
      const r = await Promise.race([p, new Promise((res) => setTimeout(() => res(null), timeoutMs))]);
      return !!(r && r.ok);
    } catch { return false; }
  }

  _url(z, x, y) { return this.src.url.replace('{z}', z).replace('{x}', x).replace('{y}', y); }

  /** Loads + decodes one Mercator tile. Resolves {ok, h}. Failed tiles decode as sea level. */
  _load(z, x, y) {
    const k = z + '/' + x + '/' + y;
    const c = this.cache.get(k);
    if (c) { this.cache.delete(k); this.cache.set(k, c); return c instanceof Promise ? c : Promise.resolve(c); }
    this.inFlight++;
    const p = fetch(this._url(z, x, y))
      .then((r) => { if (!r.ok) throw new Error('HTTP ' + r.status); return r.blob(); })
      .then((b) => createImageBitmap(b))
      .then((bmp) => {
        const cv = new OffscreenCanvas(256, 256);
        const g = cv.getContext('2d', { willReadFrequently: true });
        g.drawImage(bmp, 0, 0, 256, 256);
        const d = g.getImageData(0, 0, 256, 256).data;
        const h = new Float32Array(256 * 256);
        for (let i = 0, j = 0; i < h.length; i++, j += 4) h[i] = d[j] * 256 + d[j + 1] + d[j + 2] / 256 - 32768;
        return { ok: true, h };
      })
      .catch((e) => {
        this.failures++;
        if (this.failures === 1 || this.failures === 50) {
          diag('terrain-error', { provider: 'terrarium', failures: this.failures, message: String(e && e.message) });
        }
        return { ok: false, h: null };
      })
      .then((res) => {
        this.inFlight--;
        this.cache.set(k, res);
        while (this.cache.size > this.maxCache) this.cache.delete(this.cache.keys().next().value);
        return res;
      });
    this.cache.set(k, p);
    return p;
  }

  _merc(lat, lon, z) {
    const n = Math.pow(2, z) * 256;
    const la = Math.max(-85.0511, Math.min(85.0511, lat)) * Math.PI / 180;
    return [(lon + 180) / 360 * n, (1 - Math.log(Math.tan(la) + 1 / Math.cos(la)) / Math.PI) / 2 * n];
  }

  _sample(tiles, z, px, py) {
    const n = Math.pow(2, z) * 256;
    px = Math.min(Math.max(px - 0.5, 0), n - 1.001); py = Math.min(Math.max(py - 0.5, 0), n - 1.001);
    const x0 = Math.floor(px), y0 = Math.floor(py);
    const fx = px - x0, fy = py - y0;
    const v = (X, Y) => {
      const t = tiles.get(((X >> 8) + '/' + (Y >> 8)));
      return (t && t.h) ? t.h[(Y & 255) * 256 + (X & 255)] : 0;
    };
    const a = v(x0, y0), b = v(x0 + 1, y0), c = v(x0, y0 + 1), d = v(x0 + 1, y0 + 1);
    return (a * (1 - fx) + b * fx) * (1 - fy) + (c * (1 - fx) + d * fx) * fy;
  }

  _tile(x, y, level) {
    const ts = this.provider.tilingScheme;
    const rect = ts.tileXYToRectangle(x, y, level);
    const west = Cesium.Math.toDegrees(rect.west), east = Cesium.Math.toDegrees(rect.east);
    const north = Cesium.Math.toDegrees(rect.north), south = Cesium.Math.toDegrees(rect.south);
    const z = Math.max(0, Math.min(this.maxZoom, level + 1));
    const [ax, ay] = this._merc(north, west, z);
    const [bx, by] = this._merc(south, east, z);
    const nt = Math.pow(2, z);
    // pixels needed: floor(p - 0.5) .. floor(p - 0.5) + 1 (bilinear), so pad by one pixel
    const tx0 = Math.max(0, Math.floor((ax - 1) / 256)), tx1 = Math.min(nt - 1, Math.floor((bx + 1) / 256));
    const ty0 = Math.max(0, Math.floor((ay - 1) / 256)), ty1 = Math.min(nt - 1, Math.floor((by + 1) / 256));

    const keys = [];
    let missing = 0;
    for (let tx = tx0; tx <= tx1; tx++) for (let ty = ty0; ty <= ty1; ty++) {
      keys.push([tx, ty]);
      const c = this.cache.get(z + '/' + tx + '/' + ty);
      if (!c) missing++;
    }
    // Throttle: at most ~maxInFlight downloads at once (a low-level tile that needs more than
    // that is still started when nothing else is in flight, so it can never starve).
    if (missing > 0 && this.inFlight > 0 && this.inFlight + missing > this.maxInFlight) return undefined;

    const W = this.W;
    return Promise.all(keys.map(([tx, ty]) => this._load(z, tx, ty))).then((res) => {
      const tiles = new Map();
      keys.forEach(([tx, ty], i) => tiles.set(tx + '/' + ty, res[i]));
      const out = new Float32Array(W * W);
      for (let r = 0; r < W; r++) {
        const lat = north + (south - north) * r / (W - 1);
        for (let c = 0; c < W; c++) {
          const lon = west + (east - west) * c / (W - 1);
          const [px, py] = this._merc(lat, lon, z);
          out[r * W + c] = this._sample(tiles, z, px, py);
        }
      }
      return out;
    });
  }

  /** Exact DEM height at a point (highest zoom). */
  async heightAt(lat, lon) {
    const z = this.maxZoom;
    const [px, py] = this._merc(lat, lon, z);
    const tx = Math.floor((px - 0.5) / 256), ty = Math.floor((py - 0.5) / 256);
    const keys = [];
    for (let dx = 0; dx <= 1; dx++) for (let dy = 0; dy <= 1; dy++) keys.push([tx + dx, ty + dy]);
    const res = await Promise.all(keys.map(([a, b]) => this._load(z, a, b)));
    const tiles = new Map();
    keys.forEach(([a, b], i) => tiles.set(a + '/' + b, res[i]));
    if (!res.some((r) => r.ok)) throw new Error('DEM tile unavailable');
    return this._sample(tiles, z, px, py);
  }
}
