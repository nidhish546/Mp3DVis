let now = 0;
globalThis.performance = { now: () => now };
globalThis.window = { CFG: { SMOOTH: { minDelayMs: 60, maxDelayMs: 700, intervalFactor: 1.6, resetGapMs: 2000, predictedAfterMs: 2500 } } };
const { Bridge } = await import('../../src/Mp3DVis.Render.Web/web/app/bridge.js');
for (const [rate, jit, lat] of [[4, 40, 150], [10, 15, 50], [25, 8, 20], [2, 80, 300]]) {
  const b = new Bridge(); b.connected = true;
  const period = 1000 / rate; let nextTx = 0; const queue = []; const out = [];
  let hostT = 1e12; let seed = 1; const rnd = () => ((seed = (seed * 16807) % 2147483647) / 2147483647);
  for (now = 0; now < 20000; now += 1000 / 60) {
    while (nextTx <= now) {  // vehicle moves 10 m/s east: x = t/100
      queue.push({ due: nextTx + lat + rnd() * jit, msg: { type: 'pose', t: hostT + nextTx, x: nextTx / 100 } });
      nextTx += period;
    }
    for (let i = queue.length - 1; i >= 0; i--) if (queue[i].due <= now) { b._onMessage(queue[i].msg); queue.splice(i, 1); }
    const br = b.bracket(now);
    if (br && now > 3000) out.push(br.a.x + (br.b.x - br.a.x) * br.f);
  }
  const d = out.slice(1).map((v, i) => v - out[i]);
  const mean = d.reduce((a, c) => a + c, 0) / d.length;
  const holds = d.filter(x => x < mean * 0.2).length;
  console.log(`${rate} Hz input, jitter ${jit} ms: frames ${d.length}, mean step ${mean.toFixed(3)} m, max ${Math.max(...d).toFixed(3)}, min ${Math.min(...d).toFixed(3)}, stalled frames ${holds}, delay ${b.delayMs.toFixed(0)} ms`);
}
