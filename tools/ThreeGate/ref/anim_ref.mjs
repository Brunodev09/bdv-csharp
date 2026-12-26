// Reference recorder for the BdvEngine.Three animation port: runs deterministic scenarios on three.js r186 itself
// and writes every animated value after every mixer update to anim_reference.json (next to this file).
//   node anim_ref.mjs
// The C# kit test (AnimationTests.cs) replays the very same scenarios and compares (1e-6, events exact).
const THREE = await import(`${process.env.HOME}/dev/bdv-eng3/threejs-ref/node_modules/three/build/three.module.js`);
import fs from 'fs';
import path from 'path';
import { fileURLToPath } from 'url';

const DT = 1 / 30;
const out = { revision: THREE.REVISION, scenarios: {}, misc: {} };
const {
	AnimationMixer, AnimationClip, AnimationUtils, PropertyBinding, KeyframeTrack,
	VectorKeyframeTrack, QuaternionKeyframeTrack, NumberKeyframeTrack, ColorKeyframeTrack, BooleanKeyframeTrack, StringKeyframeTrack,
	LinearInterpolant, CubicInterpolant, DiscreteInterpolant, QuaternionLinearInterpolant,
} = THREE;

// silence three's warnings / errors (expected for the invalid-track checks)
THREE.setConsoleFunction?.( () => {} );

// ── rig ──────────────────────────────────────────────────────────────────────────────────────

function makeRig() {

	const root = new THREE.Group(); root.name = 'root';
	const body = new THREE.Object3D(); body.name = 'body';
	const arm = new THREE.Object3D(); arm.name = 'arm';
	body.add( arm ); root.add( body );
	const geo = new THREE.BufferGeometry();
	geo.setAttribute( 'position', new THREE.Float32BufferAttribute( [ 0, 0, 0, 1, 0, 0, 0, 1, 0 ], 3 ) );
	const m1 = new THREE.Float32BufferAttribute( [ 0, 0, 0, 0, 0.1, 0, 0, 0, 0 ], 3 ); m1.name = 'smile';
	const m2 = new THREE.Float32BufferAttribute( [ 0, 0, 0, 0, 0, 0, 0.2, 0, 0 ], 3 ); m2.name = 'frown';
	geo.morphAttributes.position = [ m1, m2 ];
	const mat = new THREE.MeshStandardMaterial();
	mat.color.r = 0.2; mat.color.g = 0.4; mat.color.b = 0.6;
	mat.roughness = 0.5; mat.opacity = 1;
	const face = new THREE.Mesh( geo, mat ); face.name = 'face';
	root.add( face );
	// a non-trivial original state (restored / blended against)
	body.position.set( 0.5, -0.25, 1 );
	body.quaternion.set( 0, 0, 0.2588190451, 0.9659258263 );
	arm.position.set( 0, 1, 0 );
	arm.scale.set( 1, 2, 1 );
	face.morphTargetInfluences[ 0 ] = 0.25;
	return { root, body, arm, face, mat };

}

function snapshot( r ) {

	return [
		...r.root.position.toArray(),
		...r.body.position.toArray(), ...r.body.quaternion.toArray(), ...r.body.scale.toArray(),
		...r.arm.position.toArray(), ...r.arm.quaternion.toArray(), ...r.arm.scale.toArray(),
		...r.face.morphTargetInfluences,
		r.mat.opacity, r.mat.color.r, r.mat.color.g, r.mat.color.b, r.mat.roughness,
		r.root.visible ? 1 : 0, r.body.visible ? 1 : 0, r.face.position.x,
	];

}

function actionState( mixer, actions ) {

	const v = [ mixer.time ];
	for ( const a of actions ) v.push( a.time, a.getEffectiveWeight(), a.getEffectiveTimeScale(), a.timeScale,
		a.isRunning() ? 1 : 0, a.enabled ? 1 : 0, a.paused ? 1 : 0, a.isScheduled() ? 1 : 0 );
	return v;

}

function stats( mixer ) {

	const s = mixer.stats;
	return [ s.actions.total, s.actions.inUse, s.bindings.total, s.bindings.inUse, s.controlInterpolants.total, s.controlInterpolants.inUse ];

}

function run( name, steps, setup ) {

	const r = makeRig();
	const mixer = new AnimationMixer( r.root );
	const events = [];
	let frame = 0;
	const onEvent = ( e ) => events.push( `${frame}:${e.type}:${e.action.getClip().name}:${e.type === 'loop' ? e.loopDelta : e.direction}` );
	mixer.addEventListener( 'loop', onEvent );
	mixer.addEventListener( 'finished', onEvent );
	const ctx = setup( r, mixer );
	const frames = [], states = [], strings = [], statsLog = [];
	for ( frame = 0; frame < steps; frame ++ ) {

		if ( ctx.before ) ctx.before( frame );
		mixer.update( ctx.dt ? ctx.dt( frame ) : DT );
		frames.push( snapshot( r ) );
		states.push( actionState( mixer, ctx.actions ) );
		strings.push( r.mat.name + '|' + r.face.name );
		statsLog.push( stats( mixer ) );

	}

	out.scenarios[ name ] = { frames, states, events, strings, stats: statsLog };

}

const Q45Y = [ 0, 0.38268343236, 0, 0.92387953251 ];

// 1. linear vector tracks (+ root '.position'), LoopRepeat wrap
run( 'linear_vector', 75, ( r, mixer ) => {

	const clip = new AnimationClip( 'lin', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 0.5, 1.2, 2 ], [ 0, 0, 0, 1, 2, 3, - 1, 0.5, 2, 0, 0, 0 ] ),
		new VectorKeyframeTrack( 'arm.scale', [ 0, 1, 2 ], [ 1, 1, 1, 2, 0.5, 1.5, 1, 1, 1 ] ),
		new VectorKeyframeTrack( '.position', [ 0, 1.7 ], [ 0, 0, 0, 0.3, 0.2, 0.1 ] ),
	] );
	return { actions: [ mixer.clipAction( clip ).play() ] };

} );

// 2. quaternion slerp (sign flip, nlerp branch)
run( 'quaternion_slerp', 80, ( r, mixer ) => {

	const clip = new AnimationClip( 'quat', - 1, [
		new QuaternionKeyframeTrack( 'arm.quaternion', [ 0, 0.6, 1.2, 1.5, 2.4 ],
			[ 0, 0, 0, 1, ...Q45Y, 0.5, 0.5, 0.5, 0.5, - 0.5, - 0.5, - 0.5, - 0.5, 0.1, 0.2, 0.3, 0.927361849 ] ),
		new QuaternionKeyframeTrack( 'body.quaternion', [ 0, 1, 2 ],
			[ 0, 0, 0, 1, 0, 0, 0.0001, 0.999999995, 0.7071068, 0, 0, - 0.7071068 ] ),
	] );
	return { actions: [ mixer.clipAction( clip ).play() ] };

} );

// 3. discrete + smooth (cubic) interpolation, endings, LoopRepeat x2 with clamp
run( 'discrete_smooth', 90, ( r, mixer ) => {

	const clipA = new AnimationClip( 'ds', - 1, [
		new NumberKeyframeTrack( 'face.morphTargetInfluences[smile]', [ 0, 0.3, 0.9, 1.5 ], [ 0, 1, 0.25, 0.75 ], THREE.InterpolateDiscrete ),
		new VectorKeyframeTrack( 'body.position', [ 0, 0.4, 1.0, 1.7, 2.2 ], [ 0, 0, 0, 1, 2, 0, 2, - 1, 1, 0.5, 0.5, 3, 0, 0, 0 ], THREE.InterpolateSmooth ),
	] );
	const clipB = new AnimationClip( 'cub', - 1, [
		new VectorKeyframeTrack( 'arm.position', [ 0, 0.5, 0.8, 1.3 ], [ 0, 0, 0, 1, 1, 1, 0, 2, - 1, 3, 0, 0 ], THREE.InterpolateSmooth ),
		new NumberKeyframeTrack( 'face.material.roughness', [ 0, 0.5, 1.3 ], [ 0.2, 0.9, 0.1 ], THREE.InterpolateSmooth ),
	] );
	const a = mixer.clipAction( clipA ).play();
	const b = mixer.clipAction( clipB );
	b.zeroSlopeAtStart = false; b.zeroSlopeAtEnd = false;
	b.setLoop( THREE.LoopRepeat, 2 ); b.clampWhenFinished = true;
	b.play();
	return { actions: [ a, b ] };

} );

// 4. LoopOnce with / without clampWhenFinished
run( 'loop_once', 60, ( r, mixer ) => {

	const c1 = new AnimationClip( 'once_clamp', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 0.75, 1.5 ], [ 0, 0, 0, 2, 1, 0, 4, 4, 4 ] ),
		new NumberKeyframeTrack( 'face.material.opacity', [ 0, 1.5 ], [ 1, 0.2 ] ),
	] );
	const c2 = new AnimationClip( 'once_free', - 1, [
		new VectorKeyframeTrack( 'arm.position', [ 0, 1.0 ], [ 0, 0, 0, - 3, 1, 2 ] ),
		new QuaternionKeyframeTrack( 'arm.quaternion', [ 0, 1 ], [ 0, 0, 0, 1, 0, 0.7071068, 0, 0.7071068 ] ),
	] );
	const a = mixer.clipAction( c1 ).setLoop( THREE.LoopOnce ); a.clampWhenFinished = true; a.play();
	const b = mixer.clipAction( c2 ).setLoop( THREE.LoopOnce ); b.play();
	return { actions: [ a, b ] };

} );

// 5. LoopPingPong with repetitions = 3
run( 'pingpong', 110, ( r, mixer ) => {

	const clip = new AnimationClip( 'pp', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 0.4, 1 ], [ 0, 0, 0, 1, 3, 0, 2, 0, 1 ] ),
		new NumberKeyframeTrack( 'face.morphTargetInfluences[frown]', [ 0, 0.5, 1 ], [ 0, 1, 0.3 ], THREE.InterpolateSmooth ),
		new QuaternionKeyframeTrack( 'body.quaternion', [ 0, 1 ], [ 0, 0, 0, 1, 0, 0, 0.38268343236, 0.92387953251 ] ),
	] );
	const a = mixer.clipAction( clip ).setLoop( THREE.LoopPingPong, 3 ); a.play();
	return { actions: [ a ] };

} );

// 6. two actions blended with weights 0.3 / 0.7 (then 0.2, then pause)
run( 'blend_weights', 65, ( r, mixer ) => {

	const c1 = new AnimationClip( 'w1', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 1, 2 ], [ 0, 0, 0, 4, 0, 0, 0, 0, 0 ] ),
		new QuaternionKeyframeTrack( 'body.quaternion', [ 0, 2 ], [ 0, 0, 0, 1, 0, 0.7071068, 0, 0.7071068 ] ),
		new VectorKeyframeTrack( 'arm.scale', [ 0, 2 ], [ 1, 1, 1, 3, 3, 3 ] ),
	] );
	const c2 = new AnimationClip( 'w2', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 1.5 ], [ 0, 2, 0, 0, - 2, 1 ] ),
		new QuaternionKeyframeTrack( 'body.quaternion', [ 0, 1.5 ], [ 0, 0, 0, 1, 0.7071068, 0, 0, 0.7071068 ] ),
		new ColorKeyframeTrack( 'face.material.color', [ 0, 1.5 ], [ 1, 0, 0, 0, 0, 1 ] ),
	] );
	const a = mixer.clipAction( c1 ); a.setEffectiveWeight( 0.3 ); a.play();
	const b = mixer.clipAction( c2 ); b.setEffectiveWeight( 0.7 ); b.play();
	return {
		actions: [ a, b ],
		before: ( f ) => {

			if ( f === 40 ) b.setEffectiveWeight( 0.2 );
			if ( f === 50 ) a.paused = true;

		}
	};

} );

// 7. crossFadeTo with warp
run( 'crossfade_warp', 80, ( r, mixer ) => {

	const cA = new AnimationClip( 'walk', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 0.5, 1 ], [ 0, 0, 0, 0, 1, 0, 0, 0, 0 ] ),
		new QuaternionKeyframeTrack( 'arm.quaternion', [ 0, 1 ], [ 0, 0, 0, 1, 0, 0, 0.7071068, 0.7071068 ] ),
	] );
	const cB = new AnimationClip( 'run', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 0.8, 1.6 ], [ 0, 0, 0, 2, 2, 0, 0, 0, 0 ] ),
		new QuaternionKeyframeTrack( 'arm.quaternion', [ 0, 1.6 ], [ 0, 0, 0, 1, 0.7071068, 0, 0, 0.7071068 ] ),
		new NumberKeyframeTrack( 'face.material.opacity', [ 0, 1.6 ], [ 1, 0.4 ] ),
	] );
	const a = mixer.clipAction( cA ).play();
	const b = mixer.clipAction( cB );
	return {
		actions: [ a, b ],
		before: ( f ) => {

			if ( f === 20 ) {

				b.enabled = true; b.setEffectiveTimeScale( 1 ); b.setEffectiveWeight( 1 ); b.time = 0; b.play();
				a.crossFadeTo( b, 0.5, true );

			}

		}
	};

} );

// 8. fadeOut (→ disabled), halt (→ paused), reset().fadeIn, warp, stop
run( 'fade_halt', 85, ( r, mixer ) => {

	const cA = new AnimationClip( 'fadey', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 1, 2 ], [ 0, 0, 0, 1, 1, 1, 0, 0, 0 ] ),
		new NumberKeyframeTrack( 'face.morphTargetInfluences[smile]', [ 0, 2 ], [ 0, 1 ] ),
	] );
	const cB = new AnimationClip( 'halty', - 1, [
		new VectorKeyframeTrack( 'arm.position', [ 0, 3 ], [ 0, 0, 0, 3, 0, 0 ] ),
		new VectorKeyframeTrack( 'arm.scale', [ 0, 1.5, 3 ], [ 1, 1, 1, 2, 2, 2, 1, 1, 1 ] ),
	] );
	const a = mixer.clipAction( cA ).play();
	const b = mixer.clipAction( cB ).play();
	return {
		actions: [ a, b ],
		before: ( f ) => {

			if ( f === 10 ) a.fadeOut( 0.6 );
			if ( f === 15 ) b.halt( 0.5 );
			if ( f === 45 ) a.reset().fadeIn( 0.3 );
			if ( f === 50 ) { b.paused = false; b.warp( 0.5, 2, 0.4 ); }
			if ( f === 70 ) a.stop();

		}
	};

} );

// 9. additive layers (makeClipAdditive with an interpolated reference frame / another reference clip)
function additiveClips() {

	const base = new AnimationClip( 'base', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 1, 2 ], [ 0, 0, 0, 1, 0, 0, 0, 0, 0 ] ),
		new QuaternionKeyframeTrack( 'body.quaternion', [ 0, 2 ], [ 0, 0, 0, 1, ...Q45Y ] ),
		new VectorKeyframeTrack( 'arm.scale', [ 0, 2 ], [ 1, 1, 1, 1.5, 1.5, 1.5 ] ),
	] );
	const add = new AnimationClip( 'add', - 1, [
		new VectorKeyframeTrack( 'body.position', [ 0, 0.25, 0.5, 1 ], [ 0, 0, 0, 0, 1, 0, 0, 0.5, 0.5, 0, 0, 0 ] ),
		new QuaternionKeyframeTrack( 'body.quaternion', [ 0, 0.5, 1 ], [ 0, 0, 0, 1, 0.25881905, 0, 0, 0.96592583, 0, 0, 0, 1 ] ),
		new NumberKeyframeTrack( 'face.morphTargetInfluences[frown]', [ 0, 0.5, 1 ], [ 0.1, 0.8, 0.1 ] ),
		new BooleanKeyframeTrack( 'body.visible', [ 0, 0.5 ], [ true, false ] ),
	] );
	AnimationUtils.makeClipAdditive( add, 5 );
	const add2 = AnimationUtils.makeClipAdditive( new AnimationClip( 'add2', - 1, [
		new VectorKeyframeTrack( 'arm.scale', [ 0, 1 ], [ 1, 1, 1, 2, 1, 1 ] ),
	] ), 0, base );
	return { base, add, add2 };

}

run( 'additive', 70, ( r, mixer ) => {

	const { base, add, add2 } = additiveClips();
	const a = mixer.clipAction( base ).play();
	const b = mixer.clipAction( add ); b.setEffectiveWeight( 0.6 ); b.play();
	const c = mixer.clipAction( add2 ).play();
	return { actions: [ a, b, c ] };

} );

// 10. negative timeScale, setTime, startAt, mixer.timeScale, reversed LoopOnce
run( 'reverse_settime', 70, ( r, mixer ) => {

	const cR = new AnimationClip( 'rev', - 1, [ new VectorKeyframeTrack( 'body.position', [ 0, 0.5, 1.5 ], [ 0, 0, 0, 1, 2, 3, 3, 0, - 1 ] ) ] );
	const cO = new AnimationClip( 'revonce', - 1, [ new VectorKeyframeTrack( 'arm.position', [ 0, 1 ], [ 0, 0, 0, 5, 5, 5 ] ) ] );
	const cS = new AnimationClip( 'sched', - 1, [ new NumberKeyframeTrack( 'face.material.opacity', [ 0, 1 ], [ 1, 0 ] ) ] );
	const a = mixer.clipAction( cR ); a.timeScale = - 1; a.play();
	const b = mixer.clipAction( cO ); b.setLoop( THREE.LoopOnce, 1 ); b.timeScale = - 1; b.clampWhenFinished = true;
	const c = mixer.clipAction( cS ); c.startAt( 0.5 ); c.play();
	return {
		actions: [ a, b, c ],
		before: ( f ) => {

			if ( f === 0 ) mixer.setTime( 1.3 );
			if ( f === 5 ) { b.time = 1; b.play(); }
			if ( f === 30 ) mixer.timeScale = 0.5;
			if ( f === 45 ) mixer.timeScale = - 1;

		}
	};

} );

// 11. morph targets, material scalar / color, bool and string tracks, property-index bindings
run( 'morph_material', 70, ( r, mixer ) => {

	const clip = new AnimationClip( 'mm', - 1, [
		new NumberKeyframeTrack( 'face.morphTargetInfluences[smile]', [ 0, 1, 2 ], [ 0, 1, 0 ] ),
		new NumberKeyframeTrack( 'face.morphTargetInfluences[1]', [ 0, 2 ], [ 1, 0 ] ),
		new NumberKeyframeTrack( 'face.material.opacity', [ 0, 0.5, 2 ], [ 1, 0.3, 0.9 ] ),
		new ColorKeyframeTrack( 'face.material.color', [ 0, 1, 2 ], [ 1, 0, 0, 0, 1, 0, 0, 0, 1 ] ),
		new BooleanKeyframeTrack( '.visible', [ 0, 0.7, 1.4 ], [ true, false, true ] ),
		new BooleanKeyframeTrack( 'body.visible', [ 0, 1 ], [ false, true ] ),
		new StringKeyframeTrack( 'face.material.name', [ 0, 0.5, 1.5 ], [ 'a', 'b', 'c' ] ),
		new NumberKeyframeTrack( 'face.position[x]', [ 0, 2 ], [ 0, 4 ] ),
		new NumberKeyframeTrack( 'arm.quaternion[y]', [ 0, 2 ], [ 0, 0.5 ] ),
		new NumberKeyframeTrack( 'nobody.position[x]', [ 0, 1 ], [ 0, 1 ] ), // unresolvable: warned & skipped
	] );
	return { actions: [ mixer.clipAction( clip ).play() ] };

} );

// 12. subclip + CreateFromMorphTargetSequence on a local root
function bigClip() {

	const times = [], vals = [];
	for ( let i = 0; i < 60; i ++ ) {

		times.push( i / 30 );
		vals.push( ( i % 7 ) * 0.25, i * 0.05, ( ( i * 13 ) % 11 ) / 10 );

	}

	return new AnimationClip( 'big', - 1, [
		new VectorKeyframeTrack( 'body.position', times, vals ),
		new NumberKeyframeTrack( 'arm.position[y]', [ 0, 0.2, 1.9 ], [ 0, 3, - 1 ] ),
	] );

}

run( 'subclip_morphseq', 70, ( r, mixer ) => {

	const sub = AnimationUtils.subclip( bigClip(), 'sub', 10, 40, 30 );
	const seq = AnimationClip.CreateFromMorphTargetSequence( 'seq', [ { name: 'smile' }, { name: 'frown' } ], 10, false );
	const a = mixer.clipAction( sub ).play();
	const b = mixer.clipAction( seq, r.face ).play();
	return { actions: [ a, b ] };

} );

// 13. events with big steps (loopDelta > 1, negative), entire-array binding, stopAllAction, uncacheClip, re-create
run( 'events_bigsteps', 26, ( r, mixer ) => {

	const clip = new AnimationClip( 'ev', 0.5, [
		new VectorKeyframeTrack( 'body.position', [ 0, 0.5 ], [ 0, 0, 0, 1, 1, 1 ] ),
		new NumberKeyframeTrack( 'face.morphTargetInfluences', [ 0, 0.5 ], [ 0, 1, 1, 0 ] ),
	] );
	const clip2 = new AnimationClip( 'ev2', - 1, [ new VectorKeyframeTrack( 'arm.position', [ 0, 0.4 ], [ 0, 0, 0, 0, 2, 0 ] ) ] );
	const actions = [];
	const a = mixer.clipAction( clip ).setLoop( THREE.LoopRepeat, 5 ); a.play(); actions.push( a );
	const b = mixer.clipAction( clip2 ).setLoop( THREE.LoopPingPong, 4 ); b.play(); actions.push( b );
	return {
		actions,
		dt: ( f ) => 0.37 + ( f % 3 ) * 0.21,
		before: ( f ) => {

			if ( f === 6 ) a.timeScale = - 1;
			if ( f === 12 ) mixer.stopAllAction();
			if ( f === 14 ) mixer.uncacheClip( clip );
			if ( f === 15 ) {

				const c = mixer.clipAction( clip ).setLoop( THREE.LoopPingPong, 3 ); c.play(); actions.push( c );
				b.play();

			}

			if ( f === 20 ) mixer.uncacheRoot( r.root );
			if ( f === 21 ) { const d = mixer.clipAction( clip2 ); d.play(); actions.push( d ); }

		}
	};

} );

// ── misc: parser, track utilities, interpolants ─────────────────────────────────────────────

const names = [ 'body.position', '.position', 'face.morphTargetInfluences[smile]', 'face.material.opacity', 'face.materials[1].opacity',
	'mesh.bones[hand].quaternion', '.position[x]', 'dir/sub:node.position', 'Armature.Bone.001.quaternion', 'uuid-1234.scale',
	'a.map.offset', 'face.material[0].color', '.morphTargetInfluences[0]' ];
out.misc.parse = names.map( ( n ) => {

	const p = PropertyBinding.parseTrackName( n );
	return [ p.nodeName ?? null, p.objectName ?? null, p.objectIndex ?? null, p.propertyName ?? null, p.propertyIndex ?? null ];

} );
out.misc.sanitize = PropertyBinding.sanitizeNodeName( 'my node.name[0]:x/y' );

{

	const t = new NumberKeyframeTrack( 'x', [ 0, 1, 2, 3, 4, 5, 6 ], [ 0, 0, 0, 1, 1, 1, 1 ] );
	t.optimize();
	const t2 = new VectorKeyframeTrack( 'v', [ 0, 1, 2, 3, 4 ], [ 0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4 ] ).trim( 1.5, 3.5 );
	const t3 = new NumberKeyframeTrack( 'bad', [ 0, 2, 1 ], [ 0, 1, 2 ] );
	const t4 = new BooleanKeyframeTrack( 'b', [ 0, 1, 2, 3 ], [ true, true, false, false ] ).optimize();
	const t5 = new NumberKeyframeTrack( 's', [ 0, 1, 1, 2, 3 ], [ 0, 1, 1, 1, 0 ], THREE.InterpolateSmooth ).optimize();
	const t6 = new NumberKeyframeTrack( 'sh', [ 0, 1, 2 ], [ 5, 6, 7 ] ).shift( 0.25 ).scale( 2 );
	out.misc.tracks = {
		optimize: [ Array.from( t.times ), Array.from( t.values ) ],
		trim: [ Array.from( t2.times ), Array.from( t2.values ) ],
		validateBad: t3.validate(), validateGood: t.validate(),
		optimizeBool: [ Array.from( t4.times ), t4.values.map( ( b ) => b ? 1 : 0 ) ],
		optimizeSmooth: [ Array.from( t5.times ), Array.from( t5.values ) ],
		shiftScale: [ Array.from( t6.times ) ],
		interp: [ t.getInterpolation(), t4.getInterpolation(), t5.getInterpolation(),
			new BooleanKeyframeTrack( 'b2', [ 0 ], [ true ] ).setInterpolation( THREE.InterpolateLinear ).getInterpolation(),
			new QuaternionKeyframeTrack( 'q', [ 0 ], [ 0, 0, 0, 1 ], THREE.InterpolateSmooth ).getInterpolation() ],
	};
	out.misc.order = AnimationUtils.getKeyframeOrder( [ 3, 1, 2, 1, 0 ] );
	out.misc.sorted = Array.from( AnimationUtils.sortedArray( [ 30, 31, 10, 11, 20, 21, 12, 13, 0, 1 ], 2, out.misc.order ) );

	const clips = AnimationClip.CreateClipsFromMorphTargetSequences(
		[ { name: 'walk_001' }, { name: 'walk_002' }, { name: 'run1' }, { name: 'run2' }, { name: 'idle' }, { name: '7' }, { name: 'walk_003' } ], 12, false );
	out.misc.morphClips = clips.map( ( c ) => [ c.name, c.duration, c.tracks.map( ( t ) => t.name + ':' + Array.from( t.times ).join( ',' ) + ':' + Array.from( t.values ).join( ',' ) ).join( ';' ) ] );

	const { add, add2 } = additiveClips();
	out.misc.additive = [ ...add.tracks.slice( 0, 3 ).map( ( t ) => Array.from( t.values ) ), Array.from( add2.tracks[ 0 ].values ), [ add.blendMode, add2.blendMode ] ];
	const sub = AnimationUtils.subclip( bigClip(), 'sub', 10, 40, 30 );
	out.misc.subclip = [ sub.duration, ...sub.tracks.map( ( t ) => [ ...Array.from( t.times ), ...Array.from( t.values ) ] ) ];
	const seq = AnimationClip.CreateFromMorphTargetSequence( 'seq', [ { name: 'smile' }, { name: 'frown' }, { name: 'x' } ], 10, true );
	out.misc.seq = [ seq.duration, ...seq.tracks.map( ( t ) => [ ...Array.from( t.times ), ...Array.from( t.values ) ] ) ];

}

{

	// interpolants: seek logic on jumping times, endings, bezier
	const ts = [ - 1, 0, 0.5, 3.2, 3.3, 6.9, 7, 8, 2.5, 0.1, - 0.5, 4.4, 4.4, 1, 5.99, 0, 7.5, 3, 6.2, 1.1, 0.95, 5 ];
	const times = new Float32Array( [ 0, 1, 2, 3, 4, 5, 6, 7 ] );
	const vals = new Float32Array( [ 0, 1, 4, 9, 16, 25, 36, 49 ] );
	const vals2 = new Float32Array( [ 0, 1, 1, 0, 2, - 1, 3, 3, 1, 0.5, 0, 0, - 2, 1, 4, 4 ] );
	const evalAll = ( interp ) => ts.flatMap( ( t ) => Array.from( interp.evaluate( t ) ) );
	const res = {};
	res.linear = evalAll( new LinearInterpolant( times, vals, 1 ) );
	res.discrete = evalAll( new DiscreteInterpolant( times, vals2, 2 ) );
	const endings = [ THREE.ZeroCurvatureEnding, THREE.ZeroSlopeEnding, THREE.WrapAroundEnding ];
	res.cubic = [];
	for ( const s of endings ) for ( const e of endings ) {

		const c = new CubicInterpolant( times, vals2, 2 );
		c.settings = { endingStart: s, endingEnd: e };
		res.cubic.push( evalAll( c ) );

	}

	const qv = new Float32Array( [ 0, 0, 0, 1, ...Q45Y, 0.5, 0.5, 0.5, 0.5, - 0.5, - 0.5, - 0.5, - 0.5, 0, 0, 0, 1, 0.7071068, 0, 0, 0.7071068, 0, 1, 0, 0, 0, 0, 0, 1 ] );
	res.quat = evalAll( new QuaternionLinearInterpolant( times, qv, 4 ) );
	const bt = new NumberKeyframeTrack( 'bz', [ 0, 1, 2 ], [ 0, 1, 0 ] );
	bt.settings = { inTangents: new Float32Array( [ - 0.3, 0, 0.7, 1.2, 1.6, 0.4 ] ), outTangents: new Float32Array( [ 0.3, 0.5, 1.4, 0.8, 2.3, 0 ] ) };
	bt.setInterpolation( THREE.InterpolateBezier );
	const bts = [ 0, 0.1, 0.25, 0.5, 0.75, 0.9, 1, 1.2, 1.5, 1.8, 2, 2.5 ];
	const bi = bt.createInterpolant();
	res.bezier = bts.flatMap( ( t ) => Array.from( bi.evaluate( t ) ) );
	const bt2 = new NumberKeyframeTrack( 'bz2', [ 0, 1, 2 ], [ 0, 1, 0 ], THREE.InterpolateBezier );
	const bi2 = bt2.createInterpolant();
	res.bezierNoTangents = bts.flatMap( ( t ) => Array.from( bi2.evaluate( t ) ) );
	out.misc.interpolants = res;

}

const dir = path.dirname( fileURLToPath( import.meta.url ) );
fs.writeFileSync( path.join( dir, 'anim_reference.json' ), JSON.stringify( out ) );
console.log( 'wrote anim_reference.json (three r' + THREE.REVISION + ', ' + Object.keys( out.scenarios ).length + ' scenarios)' );
