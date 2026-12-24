"""
inspect_glb.py - prove what is inside aircraft.glb.

Run this any time you rebuild the model, or when the rig looks inert:
    python3 tools/inspect_glb.py assets/aircraft.glb
Prints the scene graph, node names, triangle counts, materials, and whether
animation clips / skins / textures are present.
"""
import json, struct, sys

def load(path):
    data = open(path, 'rb').read()
    magic, ver, total = struct.unpack_from('<III', data, 0)
    assert magic == 0x46546C67 and ver == 2 and total == len(data), 'invalid GLB'
    off, js, blob = 12, None, None
    while off < len(data):
        clen, ctype = struct.unpack_from('<II', data, off)
        chunk = data[off+8:off+8+clen]
        if ctype == 0x4E4F534A: js = json.loads(chunk.decode('utf-8'))
        elif ctype == 0x004E4942: blob = chunk
        off += 8 + clen
    return js, blob

g, blob = load(sys.argv[1] if len(sys.argv) > 1 else 'assets/aircraft.glb')
print(f"glTF {g['asset']['version']}  generator={g['asset'].get('generator')}")
print(f"nodes={len(g['nodes'])}  meshes={len(g['meshes'])}  materials={len(g['materials'])}")
print(f"animations : {len(g.get('animations', []))}   <- 0 means procedural control only")
print(f"skins      : {len(g.get('skins', []))}")
print(f"textures   : {len(g.get('textures', []))}")
print(f"binary     : {len(blob):,} bytes\n")

tot = 0
def walk(i, d=0):
    global tot
    n = g['nodes'][i]
    line = '  ' * d + '- ' + n['name']
    if 'translation' in n:
        line += '  origin=' + str([round(x, 4) for x in n['translation']])
    if 'mesh' in n:
        parts = []
        for p in g['meshes'][n['mesh']]['primitives']:
            t = g['accessors'][p['indices']]['count'] // 3
            tot += t
            parts.append(f"{t} tris {g['materials'][p['material']]['name']}")
        line += '  [' + ' + '.join(parts) + ']'
    print(line)
    for c in n.get('children', []): walk(c, d + 1)

print('SCENE GRAPH')
for r in g['scenes'][g['scene']]['nodes']: walk(r)
print(f"\ntotal triangles: {tot:,}")
print("\nNODE NAMES (copy these into config.js NODES):")
print('  ' + ', '.join(sorted(n['name'] for n in g['nodes'])))
