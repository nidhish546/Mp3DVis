import asyncio, json, sys
from playwright.async_api import async_playwright
async def main():
    async with async_playwright() as p:
        b = await p.chromium.launch(args=["--use-gl=angle","--use-angle=swiftshader","--enable-unsafe-swiftshader","--ignore-gpu-blocklist"])
        pg = await b.new_page(viewport={'width':900,'height':600})
        pg.on('console', lambda m: print('CONSOLE', m.type, m.text[:300]))
        pg.on('pageerror', lambda e: print('PAGEERR', e))
        await pg.goto('http://127.0.0.1:8765/'+sys.argv[1])
        await pg.wait_for_function('window.ready===true', timeout=120000)
        await pg.evaluate('setFix(true)')
        for c in [(0,0,0),(90,0,0),(0,20,0),(0,0,30),(90,0,30),(45,10,-20)]:
            print('model',c, json.dumps(await pg.evaluate(f'probe{c}')))
        for c in [(0,0,0),(90,0,0),(0,20,0),(0,0,30)]:
            print('cam',c, json.dumps(await pg.evaluate(f'camprobe{c}')))
        await b.close()
asyncio.run(main())
