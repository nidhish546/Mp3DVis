/*
 * bridge.js - the C# <-> JavaScript boundary (protocol v2).
 *
 * C# posts 'pose' frames only when the vehicle state changes (Mission Planner's own
 * update rate - anything from ~2 Hz on a long-range radio to 25 Hz on USB), plus a
 * 'link' status at 2 Hz. The render loop runs at display rate (~60 Hz) regardless.
 *
 * Timing: each sample carries the C# wall-clock time it was read. We map that onto the
 * page's performance.now() clock (minimum-latency offset filter) and render a little in
 * the past - by an amount that ADAPTS to the measured sample interval - so every frame
 * interpolates between two real samples. That is what turns "jump, wait, jump" into
 * continuous motion without inventing flight that never happened.
 */

const CFG = window.CFG;

export class Bridge {
  constructor() {
    this.buffer = [];
    this.maxBuffer = 32;
    this.connected = false;
    this.onCommand = () => {};
    this.onPose = null;            // optional hook(sample) to precompute per-sample data
    this.lastRxMs = 0;
    this.offset = null;            // localTime - hostTime
    this.intervalMs = 100;
    this.jitterMs = 10;
    this.delayMs = CFG.SMOOTH.minDelayMs * 2;
    this.link = { connected: false, live: false, age: -1, transport: '', rxMs: 0 };
    this.everPosed = false;
  }

  start() {
    const wv = window.chrome && window.chrome.webview;
    if (wv) {
      wv.addEventListener('message', (e) => this._onMessage(e.data));
      this.connected = true;
      console.log('[bridge] WebView2 host connected');
    } else {
      console.warn('[bridge] no WebView2 host - standalone browser mode');
    }
  }

  _onMessage(msg) {
    if (typeof msg === 'string') { try { msg = JSON.parse(msg); } catch { return; } }
    if (!msg || !msg.type) return;

    if (msg.type === 'pose') this._onPose(msg);
    else if (msg.type === 'link') {
      msg.rxMs = performance.now();
      this.link = msg;
    } else this.onCommand(msg);
  }

  _onPose(msg) {
    const rx = performance.now();
    if (this.lastRxMs && rx - this.lastRxMs > CFG.SMOOTH.resetGapMs) this.buffer.length = 0;
    this.lastRxMs = rx;

    // Clock mapping: the smallest observed (rx - t) is the lowest-latency path. Let it
    // creep upward very slowly so host/page clock drift is tracked.
    const off = rx - msg.t;
    if (this.offset === null || off < this.offset) this.offset = off;
    else this.offset += (off - this.offset) * 0.002;

    const prev = this.buffer[this.buffer.length - 1];
    if (prev) {
      const dt = msg.t - prev.t;
      if (dt <= 0) return;                       // duplicate / out of order
      if (dt < 2000) {
        const err = Math.abs(dt - this.intervalMs);
        this.intervalMs += (dt - this.intervalMs) * 0.1;
        this.jitterMs += (err - this.jitterMs) * 0.1;
      }
    }
    msg.lt = msg.t + this.offset;               // sample time on the local clock
    if (this.onPose) this.onPose(msg);
    this.buffer.push(msg);
    if (this.buffer.length > this.maxBuffer) this.buffer.shift();
    this.everPosed = true;
  }

  /** Inject a pose without a host - used by the synthetic flight in dev mode. */
  injectPose(p) { this._onMessage(Object.assign({ type: 'pose' }, p)); }

  post(obj) {
    const wv = window.chrome && window.chrome.webview;
    if (wv) wv.postMessage(JSON.stringify(obj));
  }

  /**
   * Bracketing samples for local time `nowMs`: returns {a, b, f} with f in [0,1],
   * or null if nothing has been received. Holds the newest sample if we run out.
   */
  bracket(nowMs) {
    const n = this.buffer.length;
    if (n === 0) return null;

    const S = CFG.SMOOTH;
    const want = Math.min(S.maxDelayMs,
      Math.max(S.minDelayMs, S.intervalFactor * this.intervalMs + 2 * this.jitterMs));
    this.delayMs += (want - this.delayMs) * 0.02;   // change the delay gently

    const target = nowMs - this.delayMs;
    const newest = this.buffer[n - 1];
    if (n === 1 || target >= newest.lt) return { a: newest, b: newest, f: 1 };
    const oldest = this.buffer[0];
    if (target <= oldest.lt) return { a: oldest, b: oldest, f: 1 };

    for (let i = n - 1; i > 0; i--) {
      const a = this.buffer[i - 1];
      if (a.lt <= target) {
        const b = this.buffer[i];
        const span = b.lt - a.lt;
        return { a, b, f: span > 1e-6 ? (target - a.lt) / span : 1 };
      }
    }
    return { a: newest, b: newest, f: 1 };
  }

  /** ms since the last pose arrived (Infinity if never). */
  ageMs() {
    return this.lastRxMs === 0 ? Infinity : (performance.now() - this.lastRxMs);
  }

  /** Is the host reporting live vehicle telemetry right now? */
  isLive() {
    if (!this.connected) return true;                         // browser dev mode
    // The link message itself must be fresh (host alive) and say live.
    return this.link.live && (performance.now() - this.link.rxMs) < 2500;
  }
}
