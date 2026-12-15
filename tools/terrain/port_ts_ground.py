# [wyrdmark-terrain] Reference converter: WYRDMARK src/ground/shader.ts -> an engine terrain ground hook (docs/native/terrain.md §4).
# Used to verify that WYRDMARK's ground shader + its exported 35-layer array drop onto TerrainComponent unchanged.
#   python3 tools/terrain/port_ts_ground.py <wyrdmark>/src/ground/shader.ts <layer-names file> <out prefix>
# writes <out>.uniforms / .helpers / .main / .final = SurfaceHook Uniforms / FragmentHelpers / Fragment / Final
# (sketches/terrain_world.cs --wyrd <dir> loads them with the layers from <dir>/wyrd_ground_layers.bin/.names).
# Only renames (the vertex contract -> the terrain's per-pixel data, three.js chunk outputs -> hook outputs); every
# formula, constant and layer index is the TS one. Output: <out>.frag (FragmentHelpers), <out>.main (Fragment), <out>.final.
import re, sys
src = open(sys.argv[1]).read()
names = open(sys.argv[2]).read().split('\n')
out = sys.argv[3]
GL = {n: i for i, n in enumerate(names)}
def tmpl(fn):
    i = src.index('function %s(): string {' % fn)
    j = src.index('return /* glsl */ `', i) + len('return /* glsl */ `')
    k = src.index('`;\n}', j)
    return src[j:k]
def lin(c):  # three.js SRGBToLinear
    c = c / 255.0
    return c * 0.0773993808 if c < 0.04045 else ((c * 0.9478672986 + 0.0521327014) ** 2.4)
def C(m):
    h = int(m.group(1), 16); k = float(m.group(2)) if m.group(2) else 1.0
    r, g, b = lin((h >> 16) & 255) * k, lin((h >> 8) & 255) * k, lin(h & 255) * k
    return 'vec3(%.4f, %.4f, %.4f)' % (r, g, b)
def subst(s):
    s = re.sub(r"\$\{L\('([a-z_]+)'\)\}", lambda m: '%d.0' % GL[m.group(1)], s)
    s = re.sub(r"\$\{C\(0x([0-9a-fA-F]+)(?:,\s*([0-9.]+))?\)\}", C, s)
    s = s.replace('${MARKS_GLSL}', 'void applyMarks(inout vec3 col, inout float r, inout vec3 e, inout float rf) {}\n')
    assert '${' not in s, s[s.index('${'):s.index('${') + 80]
    return s
frag = subst(tmpl('frag'))
main = subst(tmpl('main'))
# declarations: three's varyings -> the terrain's globals; tints are white (GROUND.tintA/B/R default)
frag = frag.replace('precision highp sampler2DArray;\n', '')
frag = frag.replace('uniform vec3 uTA[9]; uniform vec3 uTB[9]; uniform vec3 uTR[9];',
                    'const vec3 uTA[9] = vec3[9](vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0));\n'
                    'const vec3 uTB[9] = vec3[9](vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0));\n'
                    'const vec3 uTR[9] = vec3[9](vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0), vec3(1.0));')
frag = frag.replace('varying vec4 vW0; varying vec4 vW1; varying vec4 vX; varying vec4 vPaint; varying vec3 vWP; varying vec3 vWN;',
                    '#define vW0 trM0\n#define vW1 trM1\n#define vX trM2\n#define vPaint trPaint\n#define vWP v_worldPos\n#define vWN trN\n#define cameraPosition u_cameraPos')
uniforms = '\n'.join(l for l in frag.split('\n') if l.startswith('uniform '))
helpers = '\n'.join(l for l in frag.split('\n') if not l.startswith('uniform '))
main = main.replace('diffuseColor.rgb = col;', 'albedo = col; rough = clamp(gRough, 0.04, 1.0); metal = 0.0; emissive += gEmit;\n'
  '  // tilled furrows: real relief (TS normal_fragment_maps)\n'
  '  { float tf = vPaint.x; vec3 nw = gN;\n'
  '    if (tf > 0.05) { float s = fract(-gWP.z * 2.0); float dhdz = -6.2832 * 0.05 * sin(6.2832 * s) * clamp(tf * 1.6 - 0.3, 0.0, 1.0) * (1.0 - smoothstep(20.0, 60.0, gDist)); nw = normalize(gN - vec3(0.0, 0.0, dhdz)); }\n'
  '    N = nw; }')
final = ('  if (gRefl > 0.001) { vec3 Vv = normalize(u_cameraPos - gWP); float fr = 0.04 + 0.96 * pow(1.0 - clamp(dot(Vv, gN), 0.0, 1.0), 5.0);'
         ' color += uSkyCol * gRefl * fr * uRefl; }')
open(out + '.uniforms', 'w').write(uniforms + '\n')
open(out + '.helpers', 'w').write(helpers)
open(out + '.main', 'w').write(main)
open(out + '.final', 'w').write(final)
print('uniforms:', uniforms.count('\n') + 1, 'helpers lines:', helpers.count('\n'), 'main lines:', main.count('\n'))
