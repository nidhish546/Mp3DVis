import asyncio, json, math, sys, time
from playwright.async_api import async_playwright

MOCK = """
window.__posted=[]; window.__cbs=[];
window.chrome = window.chrome || {};
window.chrome.webview = { addEventListener:(t,cb)=>window.__cbs.push(cb), postMessage:(m)=>window.__posted.push(m) };
window.__send = (o)=>window.__cbs.forEach(cb=>cb({data:o}));
"""
PROBE = """
(() => {
 const v = window.__veh; if(!v) return null;
 const sg=v.model._sceneGraph;
 const node=n=>{const rn=sg._runtimeNodes.find(x=>x&&x.node&&x.node.name===n);
   const m=Cesium.Matrix4.multiply(sg.computedModelMatrix, rn.computedTransform, new Cesium.Matrix4());
   return Cesium.Matrix4.getTranslation(m,new Cesium.Cartesian3());};
 const o=Cesium.Matrix4.getTranslation(sg.computedModelMatrix,new Cesium.Cartesian3());
 const inv=Cesium.Matrix4.inverse(Cesium.Transforms.eastNorthUpToFixedFrame(o),new Cesium.Matrix4());
 const enu=p=>{const q=Cesium.Matrix4.multiplyByPoint(inv,p,new Cesium.Cartesian3());return [q.x,q.y,q.z];};
 const c=Cesium.Cartographic.fromCartesian(o);
 return {nose:enu(node('gimbal_yaw')), rwing:enu(node('aileron_r')), lat:Cesium.Math.toDegrees(c.latitude), lon:Cesium.Math.toDegrees(c.longitude), h:c.height,
         status:document.getElementById('status').textContent, stale:v._staleLevel, vis: window.__vis ? window.__vis.stage.enabled : null};
})()
"""
def pose(t, lat, lon, rel, y, p, r, armed=True, landed='IN_AIR', vtol='MC', lift=0.6, push=0.0):
    D=math.pi/180
    return {"type":"pose","v":2,"seq":0,"t":t,"pos":{"lat":lat,"lon":lon,"fix":True,"msl":900+rel,"rel":rel,"agl":None},
            "att":{"y":y*D,"p":p*D,"r":r*D},"air":{"tas":0,"gs":0,"vs":0},
            "st":{"mode":"QHOVER","armed":armed,"phase":"VTOL_FLIGHT","vtol":vtol,"landed":landed,"src":"test"},
            "act":{"lift":lift,"push":push,"ail":0,"elev":0,"rud":0}}

async def main():
    async with async_playwright() as pw:
        b = await pw.chromium.launch(args=["--use-gl=angle","--use-angle=swiftshader","--enable-unsafe-swiftshader","--ignore-gpu-blocklist"])
        pg = await b.new_page(viewport={'width':640,'height':420})
        errs=[]
        pg.on('console', lambda m: (errs.append(m.text) if m.type=='error' else None, print('CONSOLE',m.type,m.text[:200]) if m.type in('error','warning') and 'GL Driver' not in m.text else None))
        pg.on('pageerror', lambda e: (errs.append(str(e)), print('PAGEERR', e)))
        await pg.add_init_script(MOCK)
        await pg.goto('http://127.0.0.1:8765/index.html?test')
        await pg.wait_for_function("window.__posted.some(m=>m.includes('\"ready\"'))", timeout=120000)
        print('READY MSG', [m for m in await pg.evaluate('window.__posted') if 'ready' in m])
        # expose internals
        await pg.evaluate("""(async()=>{ const m = await import('./app/main.js'); })()""")
        ok = await pg.evaluate("typeof window.__veh")
        print('veh exposed', ok)
        await pg.wait_for_timeout(500)
        print('IDLE', json.dumps(await pg.evaluate(PROBE)))
        await pg.screenshot(path='shot_idle.png')
        # link live + pose at yaw 90 pitch 0 roll 0
        await pg.evaluate("window.__send({type:'link',connected:true,live:true,age:0.1,transport:'UdpSerial'})")
        await pg.evaluate("window.__send({type:'setHome',lat:12.9716,lon:77.5946,msl:900})")
        T=int(time.time()*1000)
        for k,(y,p,r) in enumerate([(90,0,0)]*3):
            await pg.evaluate(f"window.__send({json.dumps(pose(T+k*100,12.9720,77.5950,50,y,p,r))})")
        await pg.wait_for_timeout(1200)
        print('YAW90', json.dumps(await pg.evaluate(PROBE)))
        for name,(y,p,r) in [('PITCHUP',(0,20,0)),('ROLLRIGHT',(0,0,30)),('ROLLLEFT',(0,0,-30)),('PITCHDOWN',(0,-20,0)),('YAW270',(270,0,0))]:
            await pg.evaluate("window.__send({type:'link',connected:true,live:true,age:0.1,transport:'UdpSerial'})")
            for k in range(3):
                await pg.evaluate(f"window.__send({json.dumps(pose(int(time.time()*1000),12.9720,77.5950,50,y,p,r))})")
                await pg.wait_for_timeout(100)
            await pg.wait_for_timeout(1500)
            print(name, json.dumps(await pg.evaluate(PROBE)))
        await pg.screenshot(path='shot_live.png')
        # smoothness: 4 Hz telemetry of a steady eastward move + yaw sweep across north; sample per frame
        await pg.evaluate("""() => { window.__trace=[]; window.__rm = window.__veh.viewer.scene.postRender.addEventListener(()=>{ const v=window.__veh; const c=Cesium.Cartographic.fromCartesian(v.position); window.__trace.push([performance.now(), Cesium.Math.toDegrees(c.longitude), v.navHpr.heading]); }); return 1; }""")
        await pg.wait_for_timeout(300)
        print('trace after 300ms', await pg.evaluate("window.__trace.length"))
        T0=int(time.time()*1000)
        for k in range(24):
            await pg.evaluate("window.__send({type:'link',connected:true,live:true,age:0.1,transport:'SerialPort'})")
            yaw = (350 + k*1.5) % 360
            await pg.evaluate(f"window.__send({json.dumps(pose(int(time.time()*1000),12.9720,77.5950+k*0.00005,50,yaw,0,10))})")
            await pg.wait_for_timeout(250)
        await pg.evaluate("window.__rm()")
        tr = await pg.evaluate("window.__trace")
        print('render fps during test', len(tr)/((tr[-1][0]-tr[0][0])/1000))
        tr = tr[len(tr)//4:]
        lons=[x[1] for x in tr]
        d=[b-a for a,b in zip(lons,lons[1:])]
        moving=[x for x in d if x>0]
        print('SMOOTH frames',len(tr),'min/max step(deg lon)', min(d), max(d), 'zero-steps', sum(1 for x in d if abs(x)<1e-12), 'of', len(d))
        hd=[x[2] for x in tr]
        jumps=[abs(math.atan2(math.sin(b2-a2),math.cos(b2-a2))) for a2,b2 in zip(hd,hd[1:])]
        print('HEADING max per-frame change deg', max(jumps)*180/math.pi)
        # telemetry loss
        await pg.evaluate("window.__send({type:'link',connected:true,live:false,age:5,transport:'SerialPort'})")
        await pg.wait_for_timeout(800)
        print('LOST', json.dumps(await pg.evaluate(PROBE)))
        await pg.screenshot(path='shot_lost.png')
        # reconnect
        await pg.evaluate("window.__send({type:'link',connected:true,live:true,age:0.1,transport:'SerialPort'})")
        for k in range(3):
            await pg.evaluate(f"window.__send({json.dumps(pose(int(time.time()*1000),12.9730,77.5960,80,45,0,0))})")
            await pg.wait_for_timeout(100)
        await pg.wait_for_timeout(1500)
        print('RECONNECT', json.dumps(await pg.evaluate(PROBE)))
        # BVLOS: far away aircraft
        await pg.evaluate("window.__send({type:'setVisibility',mode:'bvlos'})")
        await pg.evaluate("window.__send({type:'setCamera',mode:'tower'})")
        await pg.wait_for_timeout(1500)
        print('BVLOS', json.dumps(await pg.evaluate(PROBE)))
        await pg.screenshot(path='shot_bvlos.png')
        print('ERRORS', errs)
        print('POSTED', [m[:160] for m in await pg.evaluate('window.__posted')])
        await b.close()
asyncio.run(main())
