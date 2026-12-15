// Reference generator for the C# geometry/curve/noise port: builds the same cases as GeoCases.cs / GeoTests.cs with
// three.js r186 itself and writes geo_reference.json next to this file.
//   node geo_ref.mjs
// The case list and every helper here must stay in sync with GeoCases.cs (names, parameters, construction order).
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const THREE_ROOT = '/Users/brunogiannotti/dev/bdv-eng3/threejs-ref/node_modules/three';
const THREE = await import( THREE_ROOT + '/build/three.module.js' );
const BufferGeometryUtils = await import( THREE_ROOT + '/examples/jsm/utils/BufferGeometryUtils.js' );
const { RoundedBoxGeometry } = await import( THREE_ROOT + '/examples/jsm/geometries/RoundedBoxGeometry.js' );
const { ConvexGeometry } = await import( THREE_ROOT + '/examples/jsm/geometries/ConvexGeometry.js' );
const { ParametricGeometry } = await import( THREE_ROOT + '/examples/jsm/geometries/ParametricGeometry.js' );
const ParametricFunctions = await import( THREE_ROOT + '/examples/jsm/geometries/ParametricFunctions.js' );
const { SimplexNoise } = await import( THREE_ROOT + '/examples/jsm/math/SimplexNoise.js' );
const { ImprovedNoise } = await import( THREE_ROOT + '/examples/jsm/math/ImprovedNoise.js' );
const { Earcut } = await import( THREE_ROOT + '/src/extras/Earcut.js' );   // not re-exported by three.module.js

const V2 = ( x, y ) => new THREE.Vector2( x, y );
const V3 = ( x, y, z ) => new THREE.Vector3( x, y, z );
const PI = Math.PI;

// ── shared shape / curve builders (mirrored in GeoCases.cs) ─────────────────────────────────────────

function heartShape() {

	const s = new THREE.Shape();
	const x = 0, y = 0;
	s.moveTo( x + 5, y + 5 );
	s.bezierCurveTo( x + 5, y + 5, x + 4, y, x, y );
	s.bezierCurveTo( x - 6, y, x - 6, y + 7, x - 6, y + 7 );
	s.bezierCurveTo( x - 6, y + 11, x - 3, y + 15.4, x + 5, y + 19 );
	s.bezierCurveTo( x + 12, y + 15.4, x + 16, y + 11, x + 16, y + 7 );
	s.bezierCurveTo( x + 16, y + 7, x + 16, y, x + 10, y );
	s.bezierCurveTo( x + 7, y, x + 5, y + 5, x + 5, y + 5 );
	return s;

}

function squareShape( size, ox, oy ) {

	const s = new THREE.Shape();
	s.moveTo( ox, oy );
	s.lineTo( ox + size, oy );
	s.lineTo( ox + size, oy + size );
	s.lineTo( ox, oy + size );
	s.lineTo( ox, oy );
	return s;

}

function holedShape() {

	const s = new THREE.Shape();
	s.moveTo( - 2, - 1.5 );
	s.lineTo( 2, - 1.5 );
	s.quadraticCurveTo( 2.6, - 1.5, 2.6, - 0.9 );
	s.lineTo( 2.6, 1.2 );
	s.bezierCurveTo( 2.6, 1.8, 1.5, 2.2, 0, 2.0 );
	s.splineThru( [ V2( - 1, 1.9 ), V2( - 2.2, 1.2 ), V2( - 2.5, 0 ) ] );
	s.lineTo( - 2, - 1.5 );
	const h1 = new THREE.Path();
	h1.absarc( - 0.8, 0.2, 0.5, 0, PI * 2, false );
	const h2 = new THREE.Path();
	h2.absellipse( 1.2, 0.3, 0.6, 0.35, 0, PI * 2, true, 0.3 );
	s.holes.push( h1, h2 );
	return s;

}

function starShape( outer, inner, n ) {

	const pts = [];
	for ( let i = 0; i < n * 2; i ++ ) {

		const r = i % 2 === 0 ? outer : inner;
		const a = i / ( n * 2 ) * PI * 2;
		pts.push( V2( Math.cos( a ) * r, Math.sin( a ) * r ) );

	}

	return new THREE.Shape( pts );

}

function vasePoints() {

	const points = [];
	for ( let i = 0; i < 10; i ++ ) points.push( V2( Math.sin( i * 0.2 ) * 10 + 5, ( i - 5 ) * 2 ) );
	return points;

}

function knotCurve( closed ) {

	return new THREE.CatmullRomCurve3( [
		V3( - 10, 0, 10 ), V3( - 5, 5, 5 ), V3( 0, 0, 0 ), V3( 5, - 5, 5 ), V3( 10, 0, 10 ), V3( 6, 8, - 4 )
	], closed );

}

function convexPoints() {

	const pts = [];
	for ( let i = 0; i < 30; i ++ ) {

		pts.push( V3( Math.sin( i * 1.7 ) * 2 + Math.cos( i * 0.3 ), Math.cos( i * 2.3 ) * 1.5, Math.sin( i * 0.7 + 1 ) * Math.cos( i * 1.3 ) * 2.5 ) );

	}

	return pts;

}

// ── geometry cases (same names / order as GeoCases.All()) ──────────────────────────────────────────

const cases = [
	[ 'box_default', () => new THREE.BoxGeometry() ],
	[ 'box_segs', () => new THREE.BoxGeometry( 2, 3, 4, 2, 3, 4 ) ],
	[ 'plane_default', () => new THREE.PlaneGeometry() ],
	[ 'plane_segs', () => new THREE.PlaneGeometry( 4, 2, 5, 3 ) ],
	[ 'circle_default', () => new THREE.CircleGeometry() ],
	[ 'circle_sector', () => new THREE.CircleGeometry( 2, 7, 0.5, PI ) ],
	[ 'ring_default', () => new THREE.RingGeometry() ],
	[ 'ring_arc', () => new THREE.RingGeometry( 0.3, 2, 9, 4, 0.2, 4 ) ],
	[ 'sphere_default', () => new THREE.SphereGeometry() ],
	[ 'sphere_partial', () => new THREE.SphereGeometry( 2, 12, 9, 0.3, PI, 0.4, 1.8 ) ],
	[ 'sphere_cap', () => new THREE.SphereGeometry( 1.5, 10, 6, 0, PI * 2, 0, PI / 3 ) ],
	[ 'cylinder_default', () => new THREE.CylinderGeometry() ],
	[ 'cylinder_open_arc', () => new THREE.CylinderGeometry( 0.5, 1.5, 3, 10, 4, true, 0.5, 4 ) ],
	[ 'cylinder_tapered', () => new THREE.CylinderGeometry( 0.7, 1.2, 2, 16, 3, false ) ],
	[ 'cone_default', () => new THREE.ConeGeometry() ],
	[ 'cone_params', () => new THREE.ConeGeometry( 1.5, 3, 12, 3, false, 0.2, 5 ) ],
	[ 'torus_default', () => new THREE.TorusGeometry() ],
	[ 'torus_arc', () => new THREE.TorusGeometry( 2, 0.5, 8, 30, PI * 1.5, 0.3, PI ) ],
	[ 'torusknot_default', () => new THREE.TorusKnotGeometry() ],
	[ 'torusknot_params', () => new THREE.TorusKnotGeometry( 1.5, 0.3, 100, 12, 3, 5 ) ],
	[ 'capsule_default', () => new THREE.CapsuleGeometry() ],
	[ 'capsule_params', () => new THREE.CapsuleGeometry( 0.5, 2, 6, 12, 3 ) ],
	[ 'lathe_default', () => new THREE.LatheGeometry() ],
	[ 'lathe_vase', () => new THREE.LatheGeometry( vasePoints(), 20, 0.2, PI * 1.7 ) ],
	[ 'shape_default', () => new THREE.ShapeGeometry() ],
	[ 'shape_holed', () => new THREE.ShapeGeometry( holedShape() ) ],
	[ 'shape_holed_fine', () => new THREE.ShapeGeometry( holedShape(), 30 ) ],
	[ 'shape_list', () => new THREE.ShapeGeometry( [ heartShape(), squareShape( 3, 20, 0 ) ], 8 ) ],
	[ 'shape_star', () => new THREE.ShapeGeometry( starShape( 2, 0.8, 7 ), 4 ) ],
	[ 'extrude_default', () => new THREE.ExtrudeGeometry() ],
	[ 'extrude_holed_bevel', () => new THREE.ExtrudeGeometry( holedShape(), { depth: 1.5, bevelEnabled: true, bevelThickness: 0.3, bevelSize: 0.2, bevelOffset: 0.05, bevelSegments: 4, curveSegments: 8 } ) ],
	[ 'extrude_holed_steps', () => new THREE.ExtrudeGeometry( holedShape(), { depth: 2, steps: 3, bevelEnabled: false } ) ],
	[ 'extrude_path', () => new THREE.ExtrudeGeometry( starShape( 0.6, 0.25, 5 ), { steps: 20, bevelEnabled: false, extrudePath: knotCurve( false ) } ) ],
	[ 'extrude_list_bevel', () => new THREE.ExtrudeGeometry( [ heartShape(), squareShape( 3, 20, 0 ) ], { depth: 3, bevelSegments: 2 } ) ],
	[ 'extrude_anon', () => new THREE.ExtrudeGeometry( heartShape(), { depth: 0.5, bevelEnabled: false, curveSegments: 5 } ) ],
	[ 'tube_default', () => new THREE.TubeGeometry() ],
	[ 'tube_open', () => new THREE.TubeGeometry( knotCurve( false ), 40, 0.3, 6, false ) ],
	[ 'tube_closed', () => new THREE.TubeGeometry( knotCurve( true ), 50, 0.25, 8, true ) ],
	[ 'edges_box_15', () => new THREE.EdgesGeometry( new THREE.BoxGeometry( 1, 2, 3, 2, 2, 2 ), 15 ) ],
	[ 'edges_sphere_15', () => new THREE.EdgesGeometry( new THREE.SphereGeometry( 1, 16, 8 ), 15 ) ],
	[ 'edges_extrude', () => new THREE.EdgesGeometry( new THREE.ExtrudeGeometry( holedShape(), { depth: 1, bevelEnabled: false } ) ) ],
	[ 'wireframe_box', () => new THREE.WireframeGeometry( new THREE.BoxGeometry( 1, 1, 1, 2, 2, 2 ) ) ],
	[ 'wireframe_ico', () => new THREE.WireframeGeometry( new THREE.IcosahedronGeometry( 1, 1 ) ) ],
	[ 'icosahedron_0', () => new THREE.IcosahedronGeometry() ],
	[ 'icosahedron_1', () => new THREE.IcosahedronGeometry( 1.5, 1 ) ],
	[ 'icosahedron_2', () => new THREE.IcosahedronGeometry( 2, 2 ) ],
	[ 'octahedron_0', () => new THREE.OctahedronGeometry() ],
	[ 'octahedron_2', () => new THREE.OctahedronGeometry( 1.2, 2 ) ],
	[ 'tetrahedron_0', () => new THREE.TetrahedronGeometry() ],
	[ 'tetrahedron_1', () => new THREE.TetrahedronGeometry( 0.8, 1 ) ],
	[ 'dodecahedron_0', () => new THREE.DodecahedronGeometry() ],
	[ 'dodecahedron_1', () => new THREE.DodecahedronGeometry( 1.3, 1 ) ],
	[ 'polyhedron_cube_1', () => new THREE.PolyhedronGeometry(
		[ - 1, - 1, - 1, 1, - 1, - 1, 1, 1, - 1, - 1, 1, - 1, - 1, - 1, 1, 1, - 1, 1, 1, 1, 1, - 1, 1, 1 ],
		[ 2, 1, 0, 0, 3, 2, 0, 4, 7, 7, 3, 0, 0, 1, 5, 5, 4, 0, 1, 2, 6, 6, 5, 1, 2, 3, 7, 7, 6, 2, 4, 5, 6, 6, 7, 4 ], 2, 1 ) ],
	[ 'roundedbox_default', () => new RoundedBoxGeometry() ],
	[ 'roundedbox_params', () => new RoundedBoxGeometry( 2, 1.5, 1, 4, 0.3 ) ],
	[ 'convex_30', () => new ConvexGeometry( convexPoints() ) ],
	[ 'parametric_default', () => new ParametricGeometry() ],
	[ 'parametric_klein', () => new ParametricGeometry( ParametricFunctions.klein, 25, 25 ) ],
	[ 'parametric_mobius3d', () => new ParametricGeometry( ParametricFunctions.mobius3d, 20, 10 ) ],
	[ 'merge_box_sphere_groups', () => BufferGeometryUtils.mergeGeometries( [ new THREE.BoxGeometry( 1, 1, 1, 2, 2, 2 ), new THREE.SphereGeometry( 0.7, 12, 8 ).translate( 2, 0, 0 ) ], true ) ],
	[ 'merge_plane_circle', () => BufferGeometryUtils.mergeGeometries( [ new THREE.PlaneGeometry( 2, 2, 3, 3 ), new THREE.CircleGeometry( 1, 10 ) ] ) ],
	[ 'mergevertices_sphere', () => BufferGeometryUtils.mergeVertices( new THREE.SphereGeometry( 1, 12, 8 ) ) ],
	[ 'mergevertices_sphere_pos', () => {

		const g = new THREE.SphereGeometry( 1, 12, 8 );
		g.deleteAttribute( 'normal' );
		g.deleteAttribute( 'uv' );
		return BufferGeometryUtils.mergeVertices( g );

	} ],
	[ 'mergevertices_ico_nonindexed', () => BufferGeometryUtils.mergeVertices( new THREE.IcosahedronGeometry( 1, 1 ), 1e-3 ) ],
	[ 'creased_knot', () => BufferGeometryUtils.toCreasedNormals( new THREE.TorusKnotGeometry( 1, 0.4, 32, 6 ), 0.5 ) ],
	[ 'creased_cylinder', () => BufferGeometryUtils.toCreasedNormals( new THREE.CylinderGeometry( 1, 1, 2, 8, 2 ) ) ],
	[ 'tri_strip', () => {

		const g = new THREE.BufferGeometry();
		const pos = [];
		for ( let i = 0; i < 10; i ++ ) pos.push( Math.floor( i / 2 ), i % 2, 0 );
		g.setAttribute( 'position', new THREE.Float32BufferAttribute( pos, 3 ) );
		return BufferGeometryUtils.toTrianglesDrawMode( g, THREE.TriangleStripDrawMode );

	} ],
	[ 'tri_fan', () => {

		const g = new THREE.BufferGeometry();
		const pos = [ 0, 0, 0 ];
		for ( let i = 0; i < 9; i ++ ) pos.push( Math.cos( i * 0.5 ), Math.sin( i * 0.5 ), 0 );
		g.setAttribute( 'position', new THREE.Float32BufferAttribute( pos, 3 ) );
		g.setIndex( [ 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 ] );
		return BufferGeometryUtils.toTrianglesDrawMode( g, THREE.TriangleFanDrawMode );

	} ],
	[ 'merge_groups', () => {

		const g = new THREE.BoxGeometry( 1, 1, 1, 2, 1, 1 );
		for ( const grp of g.groups ) grp.materialIndex = grp.materialIndex % 2;
		return BufferGeometryUtils.mergeGroups( g );

	} ],
	[ 'circle_fractional', () => new THREE.CircleGeometry( 1, 7.5, 0.1, 5 ) ],
	[ 'sphere_fractional_overflow', () => new THREE.SphereGeometry( 1, 10.7, 6.2, 0, PI * 2, 0.5, PI ) ],
	[ 'ring_fractional', () => new THREE.RingGeometry( 0.5, 1.5, 6.5, 2.5 ) ],
	[ 'lathe_fractional', () => new THREE.LatheGeometry( vasePoints(), 7.6, 0, PI * 3 ) ],
	[ 'tube_fractional_radial', () => new THREE.TubeGeometry( knotCurve( false ), 12, 0.4, 5.5, false ) ],
	[ 'extrude_fractional_bevel', () => new THREE.ExtrudeGeometry( starShape( 1, 0.4, 4 ), { depth: 0.7, bevelSegments: 2.5, curveSegments: 3.5, steps: 2 } ) ],
	[ 'roundedbox_seg0', () => new RoundedBoxGeometry( 1, 2, 3, 0, 0.2 ) ],
	[ 'capsule_flat', () => new THREE.CapsuleGeometry( 0.8, - 1, 2.7, 5.2, 0 ) ],
];

// ── stats ───────────────────────────────────────────────────────────────────────────────────────────

function fnv( bytes ) {

	let h = 0x811c9dc5;
	for ( let i = 0; i < bytes.length; i ++ ) h = Math.imul( h ^ bytes[ i ], 16777619 ) >>> 0;
	return h;

}

function arrayStats( arr, asFloatBytes ) {

	let sum = 0, sumSq = 0, wsum = 0, sumAbs = 0, wsumAbs = 0;
	for ( let i = 0; i < arr.length; i ++ ) {

		const v = arr[ i ];
		sum += v; sumSq += v * v; wsum += ( i + 1 ) * v; sumAbs += Math.abs( v ); wsumAbs += ( i + 1 ) * Math.abs( v );

	}

	let hash;
	if ( asFloatBytes ) hash = fnv( new Uint8Array( arr.buffer, arr.byteOffset, arr.byteLength ) );
	else {

		const u = new Uint32Array( arr.length );
		for ( let i = 0; i < arr.length; i ++ ) u[ i ] = arr[ i ];
		hash = fnv( new Uint8Array( u.buffer ) );

	}

	return { length: arr.length, sum, sumSq, wsum, sumAbs, wsumAbs, hash };

}

function geometryStats( g ) {

	const out = {
		type: g.type,
		vertexCount: g.attributes.position ? g.attributes.position.count : 0,
		indexCount: g.index ? g.index.count : 0,
		indexType: g.index ? g.index.array.constructor.name : null,
		groups: g.groups.map( x => [ x.start, x.count, x.materialIndex ] ),
		attributeNames: Object.keys( g.attributes ),
		attributes: {},
		index: g.index ? arrayStats( g.index.array, false ) : null,
	};
	for ( const name of Object.keys( g.attributes ) ) {

		const a = g.attributes[ name ];
		out.attributes[ name ] = { count: a.count, itemSize: a.itemSize, ...arrayStats( a.array, true ) };

	}

	return out;

}

const geometries = {};
for ( const [ name, make ] of cases ) geometries[ name ] = geometryStats( make() );

// ── curves ──────────────────────────────────────────────────────────────────────────────────────────

const flat = pts => pts.flatMap( p => p.isVector3 ? [ p.x, p.y, p.z ] : [ p.x, p.y ] );
const US = [ 0, 0.1, 0.25, 0.5, 0.73, 0.9, 1 ];

function curveStats( c, is3, closed ) {

	const out = {};
	out.points = flat( c.getPoints( 16 ) );
	out.pointsDefault = flat( c.getPoints() );
	out.spaced = flat( c.getSpacedPoints( 16 ) );
	out.length = c.getLength();
	out.pointAt = flat( US.map( u => c.getPointAt( u ) ) );
	out.tangent = flat( US.map( u => c.getTangent( u ) ) );
	out.tangentAt = flat( US.map( u => c.getTangentAt( u ) ) );
	out.u2t = US.map( u => c.getUtoTmapping( u ) );
	out.u2tDist = [ c.getUtoTmapping( 0, out.length * 0.3 ) ];
	out.lengths20 = c.getLengths( 20 );
	if ( is3 ) {

		const f = c.computeFrenetFrames( 12, closed );
		out.frenet = [ ...flat( f.tangents ), ...flat( f.normals ), ...flat( f.binormals ) ];

	}

	return out;

}

function curvePath3() {

	const cp = new THREE.CurvePath();
	cp.add( new THREE.LineCurve3( V3( 0, 0, 0 ), V3( 2, 1, 0 ) ) );
	cp.add( new THREE.CubicBezierCurve3( V3( 2, 1, 0 ), V3( 3, 3, 1 ), V3( 0, 4, 2 ), V3( - 1, 2, 3 ) ) );
	cp.add( new THREE.QuadraticBezierCurve3( V3( - 1, 2, 3 ), V3( - 2, 0, 2 ), V3( - 0.5, - 1, 1 ) ) );
	cp.closePath();
	return cp;

}

function autoClosePath() {

	const p = new THREE.Path();
	p.moveTo( 0, 0 );
	p.lineTo( 3, 0 );
	p.arc( 0, 1, 1, - PI / 2, PI / 2, false );
	p.ellipse( - 1, - 1, 1, 0.5, 0, PI, true, 0.2 );
	p.autoClose = true;
	return p;

}

const curves = {
	ellipse: curveStats( new THREE.EllipseCurve( 0.5, - 0.2, 3, 1.5, 0.3, 4.5, false, 0.4 ) ),
	ellipse_cw: curveStats( new THREE.EllipseCurve( 0, 0, 2, 1, 0, PI * 1.5, true, 0 ) ),
	arc: curveStats( new THREE.ArcCurve( 1, 1, 2, 0, PI, true ) ),
	line: curveStats( new THREE.LineCurve( V2( - 1, 2 ), V2( 3, - 1 ) ) ),
	quad: curveStats( new THREE.QuadraticBezierCurve( V2( - 10, 0 ), V2( 20, 15 ), V2( 10, 0 ) ) ),
	cubic: curveStats( new THREE.CubicBezierCurve( V2( - 10, 0 ), V2( - 5, 15 ), V2( 20, 15 ), V2( 10, 0 ) ) ),
	spline: curveStats( new THREE.SplineCurve( [ V2( - 10, 0 ), V2( - 5, 5 ), V2( 0, 0 ), V2( 5, - 5 ), V2( 10, 0 ) ] ) ),
	line3: curveStats( new THREE.LineCurve3( V3( 0, 0, 0 ), V3( 1, 2, 3 ) ), true, false ),
	quad3: curveStats( new THREE.QuadraticBezierCurve3( V3( - 10, 0, 0 ), V3( 20, 15, 0 ), V3( 10, 0, 5 ) ), true, false ),
	cubic3: curveStats( new THREE.CubicBezierCurve3( V3( - 10, 0, 0 ), V3( - 5, 15, 0 ), V3( 20, 15, 0 ), V3( 10, 0, 0 ) ), true, false ),
	catmull_centripetal: curveStats( knotCurve( false ), true, false ),
	catmull_closed: curveStats( knotCurve( true ), true, true ),
	catmull_chordal: curveStats( new THREE.CatmullRomCurve3( knotCurve( false ).points, false, 'chordal' ), true, false ),
	catmull_catmullrom: curveStats( new THREE.CatmullRomCurve3( knotCurve( false ).points, false, 'catmullrom', 0.3 ), true, false ),
	shape_holed: curveStats( holedShape() ),
	path_autoclose: curveStats( autoClosePath() ),
	curvepath3: curveStats( curvePath3(), true, true ),
};

// shape extras
const hs = holedShape();
const ex = hs.extractPoints( 7 );
const shapeExtras = {
	extractShape: flat( ex.shape ),
	extractHoles: ex.holes.map( flat ),
	area: THREE.ShapeUtils.area( ex.shape ),
	isClockWise: THREE.ShapeUtils.isClockWise( ex.shape ),
	triangulate: THREE.ShapeUtils.triangulateShape( ex.shape, ex.holes ).flat(),
	clonePoints: flat( hs.clone().getPoints( 5 ) ),
};

// ShapePath.toShapes
function shapePathCase( fillRule, nested ) {

	const sp = new THREE.ShapePath();
	if ( fillRule ) sp.userData.style = { fillRule };
	// outer square (CCW)
	sp.moveTo( 0, 0 ); sp.lineTo( 10, 0 ); sp.lineTo( 10, 10 ); sp.lineTo( 0, 10 ); sp.lineTo( 0, 0 );
	// inner square: CW (a hole under nonzero) or CCW (same direction; a hole only under evenodd)
	if ( nested ) {

		sp.moveTo( 2, 2 ); sp.lineTo( 8, 2 ); sp.lineTo( 8, 8 ); sp.lineTo( 2, 8 ); sp.lineTo( 2, 2 );

	} else {

		sp.moveTo( 2, 2 ); sp.lineTo( 2, 8 ); sp.lineTo( 8, 8 ); sp.lineTo( 8, 2 ); sp.lineTo( 2, 2 );

	}

	// island inside the hole
	sp.moveTo( 4, 4 ); sp.lineTo( 6, 4 ); sp.quadraticCurveTo( 6.5, 5, 6, 6 ); sp.lineTo( 4, 6 ); sp.lineTo( 4, 4 );
	// separate triangle
	sp.moveTo( 20, 0 ); sp.lineTo( 25, 0 ); sp.bezierCurveTo( 25, 2, 23, 4, 22, 5 ); sp.lineTo( 20, 0 );
	const shapes = sp.toShapes();
	return shapes.map( s => ( { points: flat( s.getPoints() ), holes: s.holes.map( h => flat( h.getPoints() ) ) } ) );

}

const shapePaths = {
	nonzero: shapePathCase( null, false ),
	evenodd: shapePathCase( 'evenodd', true ),
	nonzero_same_dir: shapePathCase( null, true ),
};

// raw earcut cases
function earcutCases() {

	const out = {};
	// big ring with 2 holes (> 80 vertices → z-order hashing)
	const data = [], holes = [];
	for ( let i = 0; i < 70; i ++ ) {

		const a = i / 70 * PI * 2, r = 10 + Math.sin( i * 0.9 ) * 2;
		data.push( Math.cos( a ) * r, Math.sin( a ) * r );

	}

	holes.push( data.length / 2 );
	for ( let i = 0; i < 12; i ++ ) {

		const a = - i / 12 * PI * 2;
		data.push( - 4 + Math.cos( a ) * 2, Math.sin( a ) * 2 );

	}

	holes.push( data.length / 2 );
	for ( let i = 0; i < 9; i ++ ) {

		const a = - i / 9 * PI * 2;
		data.push( 4 + Math.cos( a ) * 1.5, 1 + Math.sin( a ) * 1.5 );

	}

	out.ring_holes = Earcut.triangulate( data, holes );
	// self-intersecting bow tie + collinear / duplicate points (filter / cure / split passes)
	out.bowtie = Earcut.triangulate( [ 0, 0, 4, 4, 4, 0, 2, 2, 0, 4, 0, 4, 0, 2 ] );
	out.collinear = Earcut.triangulate( [ 0, 0, 1, 0, 2, 0, 3, 0, 3, 3, 2, 3, 2, 1, 1, 1, 1, 3, 0, 3 ] );
	out.spiral = Earcut.triangulate( [ 0, 0, 10, 0, 10, 10, 2, 10, 2, 4, 6, 4, 6, 6, 4, 6, 4, 8, 8, 8, 8, 2, 0, 2, 5, 5, 0, 10 ] );
	// hole touching the outer ring at a vertex
	out.touching = Earcut.triangulate( [ 0, 0, 10, 0, 10, 10, 0, 10, 0, 5, 3, 3, 3, 7 ], [ 4 ] );
	return out;

}

// noise
function lcg( seed ) {

	let s = seed;
	return { random: () => {

		s = ( s * 1664525 + 1013904223 ) % 4294967296;
		return s / 4294967296;

	} };

}

const simplex = new SimplexNoise( lcg( 12345 ) );
const improved = new ImprovedNoise();
const noise = { simplex2: [], simplex3: [], simplex4: [], improved: [], perm: simplex.perm.slice( 0, 512 ) };
for ( let i = 0; i < 40; i ++ ) {

	const x = i * 0.37 - 3.1, y = i * 0.91 - 7.3, z = i * 0.53 + 0.25, w = - i * 0.29 + 1.7;
	noise.simplex2.push( simplex.noise( x, y ) );
	noise.simplex3.push( simplex.noise3d( x, y, z ) );
	noise.simplex4.push( simplex.noise4d( x, y, z, w ) );
	noise.improved.push( improved.noise( x * 1.3, y * 0.7, z * 2.1 ) );

}

const out = { three: THREE.REVISION, geometries, curves, shapeExtras, shapePaths, earcut: earcutCases(), noise };
const file = path.join( path.dirname( fileURLToPath( import.meta.url ) ), 'geo_reference.json' );
fs.writeFileSync( file, JSON.stringify( out ) );
console.log( 'wrote', file, Object.keys( geometries ).length, 'geometry cases,', Object.keys( curves ).length, 'curves' );
