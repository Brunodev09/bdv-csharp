// Records three.js r186 values for the math / scene-graph / camera / raycaster checks of tools/check_three.cs.
//   node tools/ThreeGate/ref/math_ref.mjs   (needs the threejs-ref harness' node_modules)  → math_reference.json
// Every case returns a flat number list; MathTests.cs mirrors each case 1:1 (same names, same code) in C#.
const THREE = await import(`${process.env.HOME}/dev/bdv-eng3/threejs-ref/node_modules/three/build/three.module.js`);
const { OrbitControls } = await import(`${process.env.HOME}/dev/bdv-eng3/threejs-ref/node_modules/three/examples/jsm/controls/OrbitControls.js`);
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const M = (m) => [...m.elements];
const V = (v) => v.toArray();
const cases = {};
const add = (name, fn) => { cases[name] = fn().map(Number); };
const orders = ['XYZ', 'YXZ', 'ZXY', 'ZYX', 'YZX', 'XZY'];

// ── math ───────────────────────────────────────────────────────────────────────────
add('m4_compose', () => M(new THREE.Matrix4().compose(new THREE.Vector3(1, -2, 3), new THREE.Quaternion().setFromEuler(new THREE.Euler(0.3, -0.7, 1.1)), new THREE.Vector3(2, 0.5, 1.5))));
for (const o of orders) add('m4_euler_' + o, () => M(new THREE.Matrix4().makeRotationFromEuler(new THREE.Euler(0.4, -1.2, 2.3, o))));
for (const o of orders) add('euler_from_m4_' + o, () => { const m = new THREE.Matrix4().makeRotationFromEuler(new THREE.Euler(0.4, -1.2, 2.3, 'XYZ')); return V(new THREE.Euler().setFromRotationMatrix(m, o)).slice(0, 3); });
for (const o of orders) add('quat_euler_' + o, () => V(new THREE.Quaternion().setFromEuler(new THREE.Euler(-0.5, 0.9, 1.7, o))));
add('m4_lookAt', () => M(new THREE.Matrix4().lookAt(new THREE.Vector3(4, 3, 6), new THREE.Vector3(0, 0.5, 0), new THREE.Vector3(0, 1, 0))));
add('m4_persp', () => M(new THREE.PerspectiveCamera(50, 16 / 9, 0.1, 500).projectionMatrix));
add('m4_ortho', () => M(new THREE.OrthographicCamera(-4, 6, 3, -2, 0.5, 80).projectionMatrix));
add('m4_invert', () => { const m = new THREE.Matrix4().compose(new THREE.Vector3(1, 2, 3), new THREE.Quaternion(0.1, 0.2, 0.3, 0.9).normalize(), new THREE.Vector3(1, 2, 3)); return [...M(m.clone().invert()), m.determinant()]; });
add('m4_decompose', () => { const m = new THREE.Matrix4().set(2, 0.5, 0, 3, -0.3, 1.5, 0.2, -1, 0.1, -0.4, 0.8, 2, 0, 0, 0, 1); const p = new THREE.Vector3(), q = new THREE.Quaternion(), s = new THREE.Vector3(); m.decompose(p, q, s); return [...V(p), ...V(q), ...V(s)]; });
add('m4_multiply', () => { const a = new THREE.Matrix4().makeRotationY(0.7).setPosition(1, 2, 3), b = new THREE.Matrix4().makeScale(2, 3, 4).multiply(new THREE.Matrix4().makeRotationX(-0.4)); return [...M(a.clone().multiply(b)), ...M(a.clone().premultiply(b))]; });
add('m3_normal', () => M(new THREE.Matrix3().getNormalMatrix(new THREE.Matrix4().compose(new THREE.Vector3(1, 2, 3), new THREE.Quaternion().setFromAxisAngle(new THREE.Vector3(1, 1, 0).normalize(), 0.8), new THREE.Vector3(1, 2, 0.5)))));
add('m3_uv', () => M(new THREE.Matrix3().setUvTransform(0.25, 0.1, 2, 3, 0.4, 0.5, 0.5)));
add('quat_ops', () => {
  const a = new THREE.Quaternion().setFromAxisAngle(new THREE.Vector3(0, 1, 0), 1.2), b = new THREE.Quaternion().setFromAxisAngle(new THREE.Vector3(1, 0, 1).normalize(), -0.6);
  return [...V(a.clone().slerp(b, 0.3)), ...V(a.clone().multiply(b)), ...V(a.clone().invert()), a.angleTo(b), ...V(new THREE.Quaternion().setFromUnitVectors(new THREE.Vector3(1, 0, 0), new THREE.Vector3(0, 0.6, 0.8))),
    ...V(new THREE.Quaternion().setFromRotationMatrix(new THREE.Matrix4().makeRotationFromEuler(new THREE.Euler(2.9, 0.1, -2.5)))), ...V(a.clone().rotateTowards(b, 0.2))];
});
add('vec3_ops', () => {
  const v = new THREE.Vector3(1.5, -2, 0.5), m = new THREE.Matrix4().makeRotationFromEuler(new THREE.Euler(0.3, 0.2, 0.1)).setPosition(4, 5, 6);
  const q = new THREE.Quaternion().setFromEuler(new THREE.Euler(1, 2, 3));
  return [...V(v.clone().applyMatrix4(m)), ...V(v.clone().applyQuaternion(q)), ...V(v.clone().cross(new THREE.Vector3(0.2, 1, -3))), v.angleTo(new THREE.Vector3(0, 1, 0)),
    ...V(v.clone().transformDirection(m)), ...V(v.clone().reflect(new THREE.Vector3(0, 1, 0))), ...V(v.clone().projectOnPlane(new THREE.Vector3(0, 0, 1))),
    ...V(new THREE.Vector3().setFromSphericalCoords(2, 0.7, 1.9)), ...V(new THREE.Vector3().setFromCylindricalCoords(3, 0.4, -1)),
    ...V(v.clone().lerp(new THREE.Vector3(9, 9, 9), 0.25)), v.manhattanLength(), ...V(v.clone().clampLength(0.5, 1.2))];
});
add('spherical', () => { const s = new THREE.Spherical().setFromVector3(new THREE.Vector3(-1, 2, 3)); return [s.radius, s.phi, s.theta]; });
add('color', () => {
  const c = new THREE.Color(0xc95a30), h = {};
  c.getHSL(h);
  return [c.r, c.g, c.b, c.getHex(), h.h, h.s, h.l, ...new THREE.Color().setHSL(0.3, 0.7, 0.4).toArray(), ...new THREE.Color('rgb(255, 128, 0)').toArray(),
    ...new THREE.Color('#abc').toArray(), ...new THREE.Color('hsl(200, 50%, 30%)').toArray(), ...new THREE.Color('skyblue').toArray(),
    ...new THREE.Color(0x808080).lerp(new THREE.Color(0xff0000), 0.3).toArray(), ...c.clone().offsetHSL(0.1, -0.2, 0.1).toArray(),
    ...new THREE.Color().setRGB(0.5, 0.25, 1, THREE.SRGBColorSpace).toArray(), new THREE.Color(0.2, 0.4, 0.6).getHex(), ...new THREE.Color(0x123456).lerpHSL(new THREE.Color(0xfedcba), 0.6).toArray()];
});
add('mathutils', () => {
  const r = [];
  THREE.MathUtils.seededRandom(42);
  for (let i = 0; i < 5; i++) r.push(THREE.MathUtils.seededRandom());
  r.push(THREE.MathUtils.euclideanModulo(-7, 3), THREE.MathUtils.smoothstep(0.3, 0, 1), THREE.MathUtils.smootherstep(0.3, 0, 1), THREE.MathUtils.damp(1, 5, 2, 0.1),
    THREE.MathUtils.pingpong(3.7, 2), THREE.MathUtils.mapLinear(5, 0, 10, -1, 1), THREE.MathUtils.inverseLerp(2, 6, 3), THREE.MathUtils.degToRad(33), THREE.MathUtils.floorPowerOfTwo(100), THREE.MathUtils.ceilPowerOfTwo(100));
  return r;
});
// ── scene graph / cameras ─────────────────────────────────────────────────────────────────────
add('graph', () => {
  const a = new THREE.Group(), b = new THREE.Object3D(), c = new THREE.Object3D();
  a.position.set(1, 2, 3); a.rotation.set(0.2, 0.4, 0.6); a.scale.set(2, 2, 2);
  b.position.set(-1, 0, 2); b.quaternion.setFromAxisAngle(new THREE.Vector3(0, 0, 1), 0.9);
  c.position.set(0, 1, 0); c.scale.set(1, 3, 1); c.lookAt(5, 5, 5);
  a.add(b); b.add(c); a.updateMatrixWorld(true);
  const wp = c.getWorldPosition(new THREE.Vector3()), wq = c.getWorldQuaternion(new THREE.Quaternion()), ws = c.getWorldScale(new THREE.Vector3()), wd = c.getWorldDirection(new THREE.Vector3());
  const l2w = c.localToWorld(new THREE.Vector3(1, 1, 1)), w2l = c.worldToLocal(new THREE.Vector3(1, 1, 1));
  const d = new THREE.Object3D(); d.position.set(3, 3, 3); a.add(d); d.updateMatrixWorld(); const scene = new THREE.Scene(); scene.add(a); scene.attach(d);
  return [...M(c.matrixWorld), ...V(wp), ...V(wq), ...V(ws), ...V(wd), ...V(l2w), ...V(w2l), ...V(d.position), ...V(d.quaternion), ...V(d.scale)];
});
add('camera', () => {
  const cam = new THREE.PerspectiveCamera(60, 1.5, 0.5, 200); cam.position.set(3, 4, 5); cam.lookAt(0, 1, 0); cam.updateMatrixWorld();
  cam.zoom = 1.3; cam.filmOffset = 0; cam.updateProjectionMatrix();
  const p = new THREE.Vector3(0.5, 1.5, -0.5).project(cam), u = new THREE.Vector3(0.2, -0.3, 0.4).unproject(cam);
  const o = new THREE.OrthographicCamera(-2, 2, 1, -1, 0.1, 50); o.position.set(0, 10, 0); o.lookAt(0, 0, 0); o.zoom = 2; o.updateProjectionMatrix(); o.updateMatrixWorld();
  return [...M(cam.matrixWorldInverse), ...M(cam.projectionMatrix), ...V(p), ...V(u), ...M(o.projectionMatrix), ...M(o.matrixWorldInverse), cam.getEffectiveFOV(), cam.getFocalLength()];
});
add('bounds', () => {
  const m = new THREE.Mesh(new THREE.BoxGeometry(1, 2, 3)); m.position.set(1, 1, 1); m.rotation.set(0.5, 0.6, 0.7); m.updateMatrixWorld();
  const b = new THREE.Box3().setFromObject(m), bp = new THREE.Box3().setFromObject(m, true), s = new THREE.Sphere(); b.getBoundingSphere(s);
  const g = new THREE.SphereGeometry(1.5, 12, 8); g.computeBoundingSphere(); g.computeBoundingBox();
  const fr = new THREE.Frustum().setFromProjectionMatrix(new THREE.Matrix4().multiplyMatrices(new THREE.PerspectiveCamera(50, 1, 0.1, 10).projectionMatrix, new THREE.Matrix4()));
  return [...V(b.min), ...V(b.max), ...V(bp.min), ...V(bp.max), ...V(s.center), s.radius, ...V(g.boundingSphere.center), g.boundingSphere.radius, ...V(g.boundingBox.min), ...V(g.boundingBox.max),
    fr.containsPoint(new THREE.Vector3(0, 0, -5)) ? 1 : 0, fr.containsPoint(new THREE.Vector3(0, 0, 5)) ? 1 : 0, fr.intersectsSphere(new THREE.Sphere(new THREE.Vector3(5, 0, -5), 3)) ? 1 : 0];
});
add('ray_prims', () => {
  const r = new THREE.Ray(new THREE.Vector3(-3, 0.5, 0.2), new THREE.Vector3(1, 0.1, 0.05).normalize());
  const box = new THREE.Box3(new THREE.Vector3(-1, -1, -1), new THREE.Vector3(1, 1, 1)), sph = new THREE.Sphere(new THREE.Vector3(0, 0, 0), 1.2);
  const pl = new THREE.Plane().setFromNormalAndCoplanarPoint(new THREE.Vector3(1, 0, 0), new THREE.Vector3(2, 0, 0));
  const t = r.intersectTriangle(new THREE.Vector3(0, -2, -2), new THREE.Vector3(0, 2, -2), new THREE.Vector3(0, 0, 3), false, new THREE.Vector3());
  const tri = new THREE.Triangle(new THREE.Vector3(0, 0, 0), new THREE.Vector3(2, 0, 0), new THREE.Vector3(0, 3, 1));
  return [...V(r.intersectBox(box, new THREE.Vector3())), ...V(r.intersectSphere(sph, new THREE.Vector3())), ...V(r.intersectPlane(pl, new THREE.Vector3())), ...V(t),
    r.distanceToPoint(new THREE.Vector3(1, 2, 3)), r.distanceSqToSegment(new THREE.Vector3(0, 3, 0), new THREE.Vector3(0, 3, 4)),
    ...V(tri.getNormal(new THREE.Vector3())), ...V(tri.getBarycoord(new THREE.Vector3(0.5, 0.5, 0.2), new THREE.Vector3())), tri.getArea(), ...V(tri.closestPointToPoint(new THREE.Vector3(3, 3, 3), new THREE.Vector3()))];
});
add('raycast', () => {
  const scene = new THREE.Scene();
  const box = new THREE.Mesh(new THREE.BoxGeometry(1, 1, 1), new THREE.MeshBasicMaterial()); box.name = 'box'; box.position.set(0, 0, 0); box.rotation.y = 0.3; scene.add(box);
  const sph = new THREE.Mesh(new THREE.SphereGeometry(0.5, 16, 12), new THREE.MeshBasicMaterial()); sph.name = 'sphere'; sph.position.set(0, 0, -3); scene.add(sph);
  const grp = new THREE.Group(); grp.position.set(2, 0, 0); scene.add(grp);
  const tor = new THREE.Mesh(new THREE.TorusGeometry(0.6, 0.2, 8, 24), new THREE.MeshBasicMaterial({ side: THREE.DoubleSide })); tor.name = 'torus'; grp.add(tor);
  const inst = new THREE.InstancedMesh(new THREE.BoxGeometry(0.4, 0.4, 0.4), new THREE.MeshBasicMaterial(), 5); inst.name = 'inst';
  for (let i = 0; i < 5; i++) inst.setMatrixAt(i, new THREE.Matrix4().makeTranslation(-2, -1 + i * 0.5, 0)); scene.add(inst);
  const back = new THREE.Mesh(new THREE.PlaneGeometry(2, 2), new THREE.MeshBasicMaterial()); back.name = 'plane'; back.position.set(0, 0, -6); scene.add(back);
  scene.updateMatrixWorld(true);
  const rc = new THREE.Raycaster(), out = [];
  const rays = [[[0, 0.1, 5], [0, 0, -1]], [[2, 0.05, 5], [0, 0, -1]], [[-2, 5, 0.05], [0, -1, 0]], [[0.3, 0.2, -10], [0, 0, 1]], [[2.6, 0.02, 3], [0, 0, -1]]];
  for (const [o, d] of rays) {
    rc.set(new THREE.Vector3(...o), new THREE.Vector3(...d).normalize());
    const hits = rc.intersectObjects(scene.children, true);
    out.push(hits.length);
    for (const h of hits) out.push(['box', 'sphere', 'torus', 'inst', 'plane'].indexOf(h.object.name), h.distance, ...V(h.point), h.faceIndex ?? -1, h.instanceId ?? -1, ...(h.uv ? V(h.uv) : [-1, -1]), ...(h.normal ? V(h.normal) : [0, 0, 0]));
  }
  rc.setFromCamera(new THREE.Vector2(0.1, -0.05), (() => { const c = new THREE.PerspectiveCamera(50, 1.6, 0.1, 100); c.position.set(0, 0, 5); c.updateMatrixWorld(); return c; })());
  out.push(...V(rc.ray.origin), ...V(rc.ray.direction), rc.intersectObject(scene, true).length);
  return out;
});
add('raycast_points_lines', () => {
  const pts = new THREE.Points(new THREE.BufferGeometry().setFromPoints([new THREE.Vector3(0, 0, 0), new THREE.Vector3(0.05, 0.5, 0), new THREE.Vector3(3, 0, 0)])); pts.name = 'pts';
  const line = new THREE.Line(new THREE.BufferGeometry().setFromPoints([new THREE.Vector3(-1, -1, 0), new THREE.Vector3(1, 1, 0), new THREE.Vector3(1, -1, 0)])); line.name = 'line';
  const scene = new THREE.Scene(); scene.add(pts, line); scene.updateMatrixWorld(true);
  const rc = new THREE.Raycaster(new THREE.Vector3(0.02, 0.4, 5), new THREE.Vector3(0, 0, -1)); rc.params.Points.threshold = 0.2; rc.params.Line.threshold = 0.3;
  const out = [];
  for (const h of rc.intersectObjects(scene.children)) out.push(h.object.name === 'pts' ? 0 : 1, h.distance, ...V(h.point), h.index ?? -1, h.distanceToRay ?? -1);
  return out;
});
add('orbit', () => {
  const cam = new THREE.PerspectiveCamera(50, 1.6, 0.1, 100); cam.position.set(4, 3, 6);
  const c = new OrbitControls(cam); c.target.set(0, 0.5, 0); c.update();
  c.rotateLeft(0.4); c.rotateUp(-0.2);
  const out = [...V(cam.position), ...V(cam.quaternion)];
  c.dollyIn(1.25); out.push(...V(cam.position));
  c.dollyOut(1.6); out.push(...V(cam.position));
  c.enableDamping = true; c.dampingFactor = 0.1; c.rotateLeft(0.5); for (let i = 0; i < 5; i++) c.update(); out.push(...V(cam.position));
  c.enableDamping = false; c.autoRotate = true; c.update(0.5); out.push(...V(cam.position));
  c.autoRotate = false; c.minPolarAngle = 0.3; c.maxPolarAngle = 1.2; c.rotateUp(2); out.push(c.getPolarAngle(), c.getAzimuthalAngle(), c.getDistance());
  c.minDistance = 2; c.dollyIn(10); out.push(c.getDistance());
  c.saveState(); c.rotateLeft(1); c.reset(); out.push(...V(cam.position));
  return out;
});
// ── geometry helpers on BufferGeometry ─────────────────────────────────────────────────────────
add('geometry_ops', () => {
  const g = new THREE.BoxGeometry(1, 2, 3).toNonIndexed(); g.computeVertexNormals();
  const g2 = new THREE.SphereGeometry(1, 8, 6); g2.applyMatrix4(new THREE.Matrix4().makeScale(2, 1, 1)); g2.center(); g2.rotateX(0.3); g2.translate(1, 2, 3); g2.computeBoundingBox();
  const n = g.getAttribute('normal'); let s = 0; for (let i = 0; i < n.count; i++) s += n.getX(i) * (i + 1) + n.getY(i) * 0.5 + n.getZ(i) * 0.25;
  const p = g2.getAttribute('position'); let s2 = 0; for (let i = 0; i < p.count; i++) s2 += p.getX(i) * (i % 7) + p.getY(i) - p.getZ(i) * 0.3;
  return [g.getAttribute('position').count, s, s2, ...V(g2.boundingBox.min), ...V(g2.boundingBox.max)];
});

const out = { revision: THREE.REVISION, cases };
const file = path.join(path.dirname(fileURLToPath(import.meta.url)), 'math_reference.json');
fs.writeFileSync(file, JSON.stringify(out));
console.log('wrote', file, Object.keys(cases).length, 'cases');
