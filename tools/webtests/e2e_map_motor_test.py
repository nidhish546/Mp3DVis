"""
Headless end-to-end test of the 3D panel: map/terrain providers, altitude reference,
auto-focus camera, per-motor rotor animation and the pusher.

The WebView2 host is mocked (window.chrome.webview) exactly like tools/webtests/e2e_renderer_test.py.
Online tile servers are replaced by request routing, so the test runs without internet:
  terrain  : synthetic Terrarium tiles - a 900 m plateau with a 120 m hill 1.5 km NE of home
  imagery  : synthetic coloured XYZ tiles
Run:  python3 -m http.server 8765 -d <web root>   then   python3 e2e_map_motor_test.py [--offline]
"""
import asyncio, io, json, math, sys, time
import numpy as np
from PIL import Image
from playwright.async_api import async_playwright

OFFLINE = '--offline' in sys.argv
URL = 'http://127.0.0.1:8765/index.html?test'
D = math.pi / 180
HOME = (12.9716, 77.5946)
HILL = (12.9816, 77.6046)

MOCK = """
window.__posted=[]; window.__cbs=[];
window.chrome = window.chrome || {};
window.chrome.webview = { addEventListener:(t,cb)=>window.__cbs.push(cb), postMessage:(m)=>window.__posted.push(m) };
window.__send = (o)=>window.__cbs.forEach(cb=>cb({data:o}));
"""

def terrain_height(lat, lon):
    d = np.hypot((lat - HILL[0]) * 111000, (lon - HILL[1]) * 108000)
    return 900 + 120 * np.exp(-(d / 700) ** 2)

def terrarium_png(z, x, y):
    n = 2 ** z * 256
    i, j = np.meshgrid(np.arange(256), np.arange(256))
    gx = (x * 256 + i + 0.5) / n; gy = (y * 256 + j + 0.5) / n
    lon = gx * 360 - 180
    lat = np.degrees(np.arctan(np.sinh(np.pi * (1 - 2 * gy))))
    v = terrain_height(lat, lon) + 32768
    R = np.floor(v / 256); G = np.floor(v - R * 256); B = np.floor((v - np.floor(v)) * 256)
    im = Image.fromarray(np.dstack([R, G, B]).astype(np.uint8), 'RGB')
    b = io.BytesIO(); im.save(b, 'PNG'); return b.getvalue()

def imagery_png(z, x, y):
    c = ((x * 37 + y * 91 + z * 13) % 7)
    col = [(64, 110, 60), (90, 130, 70), (120, 140, 80), (70, 100, 90), (100, 120, 60), (80, 90, 70), (130, 125, 95)][c]
    im = Image.new('RGB', (256, 256), col)
    b = io.BytesIO(); im.save(b, 'PNG'); return b.getvalue()

CORS = {'Access-Control-Allow-Origin': '*', 'Content-Type': 'image/png'}
stats = {'terr': 0, 'img': 0}

async def route(r):
    u = r.request.url
    if OFFLINE:
        return await r.abort()
    p = u.split('?')[0].split('/')
    if 'elevation-tiles-prod' in u:
        z, x, y = int(p[-3]), int(p[-2]), int(p[-1].split('.')[0]); stats['terr'] += 1
        return await r.fulfill(status=200, headers=CORS, body=terrarium_png(z, x, y))
    if 'arcgisonline' in u:
        z, y, x = int(p[-3]), int(p[-2]), int(p[-1]); stats['img'] += 1
        return await r.fulfill(status=200, headers=CORS, body=imagery_png(z, x, y))
    return await r.abort()

def pose(lat, lon, rel, y=0, p=0, r=0, mot=None, pp=None, armed=False, landed='ON_GROUND', vtol='MC', mode='QHOVER', lift=0.0, push=0.0):
    m = {"type": "pose", "v": 2, "seq": 0, "t": int(time.time() * 1000),
         "pos": {"lat": lat, "lon": lon, "fix": True, "msl": 900 + rel, "rel": rel, "agl": None},
         "att": {"y": y * D, "p": p * D, "r": r * D}, "air": {"tas": 0, "gs": 0, "vs": 0},
         "st": {"mode": mode, "armed": armed, "phase": "X", "vtol": vtol, "landed": landed, "src": "test"},
         "act": {"lift": lift, "push": push, "ail": 0, "elev": 0, "rud": 0}}
    if mot is not None: m["mot"] = mot
    if pp is not None: m["pp"] = pp
    return m

def motors(active=None, o=0.15):
    ch = {1: 5, 2: 6, 3: 7, 4: 8}
    return [{"n": n, "ch": ch[n], "pwm": int(1000 + (1000 * o if n == active else 0)), "o": (o if n == active else 0.0)} for n in (1, 2, 3, 4)]

PROBE = """(() => {
 const v=window.__veh, cam=v.viewer.scene.camera, sc=v.viewer.scene;
 const c=Cesium.Cartographic.fromCartesian(v.position);
 const win=Cesium.SceneTransforms.worldToWindowCoordinates ? Cesium.SceneTransforms.worldToWindowCoordinates(sc, v.position)
          : Cesium.SceneTransforms.wgs84ToWindowCoordinates(sc, v.position);
 const rot={}; for (const k in v.rotors) rot[k]={rate:+v.rotors[k].rate.toFixed(2), sense:v.rotors[k].sense, motors:v.rotors[k].motors, out:+v.rotors[k].output.toFixed(3)};
 return {lat:Cesium.Math.toDegrees(c.latitude), lon:Cesium.Math.toDegrees(c.longitude), h:+c.height.toFixed(2),
   camDist:+Cesium.Cartesian3.distance(cam.positionWC, v.position).toFixed(1),
   onScreen: !!win && win.x>0 && win.y>0 && win.x<sc.canvas.clientWidth && win.y<sc.canvas.clientHeight,
   win: win ? [Math.round(win.x), Math.round(win.y)] : null,
   camMode: window.__rig.mode, camState: window.__rig.state,
   groundFloor: window.__ground.floor, groundHome: window.__ground.home,
   terrain: window.__map.terrain, imagery: window.__map.imagery,
   rotors: rot, pusher: +v.pusher.rate.toFixed(2),
   globeHeightHere: sc.globe.getHeight(c) ?? null,
   status: document.getElementById('status').textContent};
})()"""

fails = []
def check(name, cond, info=''):
    print(('PASS ' if cond else 'FAIL ') + name + ('  ' + str(info) if info else ''))
    if not cond: fails.append(name)

async def send_for(pg, ms, make, hz=10):
    n = max(1, int(ms / (1000 / hz)))
    for _ in range(n):
        await pg.evaluate("window.__send({type:'link',connected:true,live:true,age:0.1,transport:'UdpSerial'})")
        await pg.evaluate(f"window.__send({json.dumps(make())})")
        await pg.wait_for_timeout(int(1000 / hz))

async def stream_until(pg, make, cond, timeout_ms=6000, hz=10):
    """Keep streaming poses (like MP does) until cond(probe) holds or the timeout expires."""
    t_end = time.time() + timeout_ms / 1000
    s = None
    while time.time() < t_end:
        await send_for(pg, 300, make, hz=hz)
        s = await pg.evaluate(PROBE)
        if cond(s): return s, True
    return s, False

async def main():
    async with async_playwright() as pw:
        b = await pw.chromium.launch(args=["--use-gl=angle", "--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--ignore-gpu-blocklist"])
        pg = await b.new_page(viewport={'width': 800, 'height': 500})
        errs = []
        pg.on('console', lambda m: errs.append(m.text) if m.type == 'error' and 'GL Driver' not in m.text and 'Failed to load resource' not in m.text else None)
        pg.on('pageerror', lambda e: errs.append(str(e)))
        await pg.route(lambda u: not u.startswith('http://127.0.0.1'), route)
        await pg.add_init_script(MOCK)
        await pg.goto(URL)
        await pg.wait_for_function("window.__posted.some(m=>m.includes('\"ready\"'))", timeout=180000)
        await pg.wait_for_timeout(9000)      # let terrain/imagery load
        diags = [json.loads(m) for m in await pg.evaluate('window.__posted') if '"diag"' in m]
        ev = {d['event']: d for d in diags}
        for d in diags: print('DIAG', json.dumps(d)[:230])

        # ---------------- A: no vehicle ----------------
        s = await pg.evaluate(PROBE); print('IDLE', json.dumps(s))
        await pg.screenshot(path='shot_A_idle.png')
        if OFFLINE:
            check('A offline: terrain falls back to ellipsoid', s['terrain'] == 'ellipsoid')
            check('A offline: aircraft on ellipsoid ground', abs(s['h'] - 0.1949) < 0.5, s['h'])
        else:
            check('A terrain provider = terrarium', s['terrain'] == 'terrarium')
            check('A imagery provider = esri', s['imagery'] == 'esri-world-imagery')
            exp = float(terrain_height(np.array(s['lat']), np.array(s['lon'])))
            check('A parked aircraft sits on terrain (+gear)', abs(s['h'] - (exp + 0.1949)) < 3.0, (s['h'], exp))
            check('A terrain + imagery tiles were requested', stats['terr'] > 0 and stats['img'] > 0, stats)
        check('A aircraft on screen', s['onScreen'], s['win'])
        check('A sensible camera distance (10..80 m)', 10 <= s['camDist'] <= 80, s['camDist'])
        check('A model/rotor/pusher nodes discovered', 'model' in ev and len(ev['model'].get('rotors', [])) == 4 and ev['model'].get('pusher') == 'prop_pusher')
        check('A NO VEHICLE status', 'NO VEHICLE' in s['status'], s['status'])

        # ---------------- B: first live position far away -> auto focus ----------------
        LAT, LON = HOME[0] + 0.03, HOME[1] + 0.03     # ~4.6 km away
        await pg.evaluate("window.__send({type:'setHome',lat:%f,lon:%f,msl:900})" % (LAT, LON))
        await pg.evaluate("window.__send(%s)" % json.dumps({"type": "motorLayout", "frame": "QUAD/X", "src": "test", "cls": 1, "typ": 1,
            "motors": [{"n": 1, "test": 1, "rot": "CCW", "roll": -0.5, "pitch": 0.5}, {"n": 2, "test": 3, "rot": "CCW", "roll": 0.5, "pitch": -0.5},
                       {"n": 3, "test": 4, "rot": "CW", "roll": 0.5, "pitch": 0.5}, {"n": 4, "test": 2, "rot": "CW", "roll": -0.5, "pitch": -0.5}]}))
        await send_for(pg, 4500, lambda: pose(LAT, LON, 0, y=45, mot=motors()), hz=10)
        s = await pg.evaluate(PROBE); print('FOCUS', json.dumps(s))
        foc = [json.loads(m) for m in await pg.evaluate('window.__posted') if 'camera-focus' in m]
        check('B exactly one auto-focus', len(foc) == 1, foc)
        check('B focus used flyTo for a far target', foc and foc[0].get('method') == 'flyTo')
        check('B camera close to aircraft after focus', s['camDist'] < 60, s['camDist'])
        check('B aircraft on screen', s['onScreen'], s['win'])
        check('B camera in chase (settling/tracking)', s['camMode'] == 'chase' and s['camState'] in ('tracking', 'settling'), (s['camMode'], s['camState']))
        await pg.screenshot(path='shot_B_focus.png')

        # ---------------- G-J: motor tests -> only the mapped rotor spins ----------------
        expect = {1: ('rotor_fr', 1), 2: ('rotor_rl', 1), 3: ('rotor_fl', -1), 4: ('rotor_rr', -1)}
        for mnum, (node, sense) in expect.items():
            s, ok = await stream_until(pg, lambda: pose(LAT, LON, 0, y=45, mot=motors(mnum)),
                                       lambda s: s['rotors'][node]['rate'] > 5)
            spinning = sorted(k for k, v in s['rotors'].items() if v['rate'] > 0.5)
            check(f'Motor test {mnum} -> only {node} spins', ok and spinning == [node], s['rotors'])
            check(f'Motor {mnum} direction {"CCW" if sense > 0 else "CW"}', s['rotors'][node]['sense'] == sense)
            check(f'Motor test {mnum}: pusher still', s['pusher'] == 0)
            if mnum == 1: await pg.screenshot(path='shot_G_motor1.png')
            await send_for(pg, 1500, lambda: pose(LAT, LON, 0, y=45, mot=motors()), hz=10)   # MP motor test ends
            s, ok = await stream_until(pg, lambda: pose(LAT, LON, 0, y=45, mot=motors()),
                                       lambda s: all(v['rate'] == 0 for v in s['rotors'].values()))
            check(f'Motor test {mnum} end -> rotor stops', ok, s['rotors'])
        s = await pg.evaluate(PROBE)
        check('all rotors stopped after tests', all(v['rate'] == 0 for v in s['rotors'].values()), s['rotors'])

        # ---------------- K: pusher only ----------------
        s, _ = await stream_until(pg, lambda: pose(LAT, LON, 60, y=45, mot=motors(), pp={"ch": 3, "pwm": 1800, "o": 0.9},
                                               armed=True, landed='IN_AIR', vtol='FW', mode='FBWA'), lambda s: s['pusher'] > 50)
        check('K fixed-wing: pusher spins', s['pusher'] > 50, s['pusher'])
        check('K fixed-wing: lift rotors stopped', all(v['rate'] == 0 for v in s['rotors'].values()), s['rotors'])
        mot_all = [{"n": n, "ch": n + 4, "pwm": 1700, "o": 0.7} for n in (1, 2, 3, 4)]
        s, _ = await stream_until(pg, lambda: pose(LAT, LON, 60, y=45, mot=mot_all, pp={"ch": 3, "pwm": 1100, "o": 0.0},
                                               armed=True, landed='IN_AIR', vtol='MC'),
                                  lambda s: all(v['rate'] > 50 for v in s['rotors'].values()) and s['pusher'] == 0)
        check('VTOL hover: all lift rotors spin', all(v['rate'] > 50 for v in s['rotors'].values()), s['rotors'])
        check('VTOL hover: pusher does NOT spin with lift rotors', s['pusher'] < 5, s['pusher'])

        # ---------------- F: altitude relative to terrain ----------------
        if not OFFLINE:
            hg = float(terrain_height(np.array(LAT), np.array(LON)))
            async def settle_h(rel):
                s, _ = await stream_until(pg, lambda: pose(LAT, LON, rel, y=45, mot=mot_all, armed=True, landed='IN_AIR'),
                                          lambda s: abs(s['h'] - (hg + rel)) < 2.5, timeout_ms=8000)
                return s
            s = await settle_h(50)
            check('F rel 50 m -> height = home terrain + 50', abs(s['h'] - (hg + 50)) < 2.5, (s['h'], hg + 50))
            s2 = await settle_h(120)
            check('F climb 70 m -> +70 m', abs((s2['h'] - s['h']) - 70) < 0.5, round(s2['h'] - s['h'], 3))
            # over the hill: same rel altitude, the terrain rises -> AGL shrinks, height unchanged
            hill_lat, hill_lon = HILL
            await pg.evaluate("window.__send({type:'setHome',lat:%f,lon:%f,msl:900})" % (LAT, LON))

        # ---------------- C/D/E + user camera: move and turn, user zoom must be kept ----------------
        await pg.mouse.move(400, 250)
        for _ in range(6):
            await pg.mouse.wheel(0, 400)       # zoom out
            await pg.wait_for_timeout(60)
        await send_for(pg, 800, lambda: pose(LAT, LON, 120, y=45, mot=mot_all, armed=True, landed='IN_AIR'), hz=10)
        s_user = await pg.evaluate(PROBE)
        t0 = time.time(); k = [0]
        def moving():
            k[0] += 1
            return pose(LAT + k[0] * 0.00004, LON + k[0] * 0.00004, 120, y=45 + k[0] * 1.5, r=15, mot=mot_all, armed=True, landed='IN_AIR')
        await send_for(pg, 3000, moving, hz=10)
        s = await pg.evaluate(PROBE); print('USER', json.dumps(s_user), '->', json.dumps(s))
        check('user zoom kept while tracking (not reset)', abs(s['camDist'] - s_user['camDist']) < 0.25 * s_user['camDist'] and s_user['camDist'] > 45,
              (s_user['camDist'], s['camDist']))
        check('aircraft stays on screen while moving/turning', s['onScreen'], s['win'])
        foc = [m for m in await pg.evaluate('window.__posted') if 'camera-focus' in m]
        check('no repeated auto-focus during flight', len(foc) == 1, len(foc))
        await pg.screenshot(path='shot_C_flight.png')

        # ---------------- L/M: loss + reconnect ----------------
        await pg.evaluate("window.__send({type:'link',connected:false,live:false,age:-1,transport:''})")
        await pg.wait_for_timeout(1500)
        s = await pg.evaluate(PROBE)
        check('L telemetry lost -> frozen, still rendering', 'TELEMETRY LOST' in s['status'], s['status'])
        await send_for(pg, 1500, moving, hz=10)
        s = await pg.evaluate(PROBE)
        check('M reconnect -> live again', s['status'].startswith('LIVE'), s['status'])

        # ---------------- free mode: rig must not move the camera ----------------
        await pg.evaluate("window.__send({type:'setCamera',mode:'free'})")
        c0 = await pg.evaluate("(()=>{const p=window.__veh.viewer.scene.camera.positionWC; return [p.x,p.y,p.z]})()")
        await send_for(pg, 1500, moving, hz=10)
        c1 = await pg.evaluate("(()=>{const p=window.__veh.viewer.scene.camera.positionWC; return [p.x,p.y,p.z]})()")
        check('free camera is not moved by telemetry', max(abs(a - b) for a, b in zip(c0, c1)) < 0.01)
        await pg.evaluate("window.__send({type:'recenter'})")
        await send_for(pg, 2500, moving, hz=10)
        s = await pg.evaluate(PROBE)
        check('re-center returns to chase on the aircraft', s['camMode'] == 'chase' and s['camDist'] < 60 and s['onScreen'], (s['camMode'], s['camDist']))

        fps = await pg.evaluate("new Promise(r=>{let n=0;const s=performance.now();const f=()=>{n++; if(performance.now()-s<2000) requestAnimationFrame(f); else r(n/2)}; requestAnimationFrame(f)})")
        print('headless render fps (software GL)', fps)
        diags = [json.loads(m) for m in await pg.evaluate('window.__posted') if '"diag"' in m]
        names = [d['event'] for d in diags]
        print('DIAG EVENTS', names)
        for need in ['map-init', 'imagery', 'terrain', 'model', 'motor-map', 'first-telemetry', 'first-position', 'camera-focus', 'motor-output', 'telemetry-lost']:
            check('diag ' + need, need in names)
        check('diag volume is bounded (< 80 events)', len(diags) < 80, len(diags))
        check('no page errors', not errs, errs[:5])
        await b.close()
    print('RESULT', 'ALL PASSED' if not fails else 'FAILED: ' + ', '.join(fails))

asyncio.run(main())
