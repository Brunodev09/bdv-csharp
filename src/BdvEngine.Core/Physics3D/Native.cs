// [wyrdmark-physics] The few joltc entry points BdvEngine.Physics3D calls itself, beside JoltPhysicsSharp: the contact and character
// listeners (raw body pointers, no managed wrapper per callback, so the step allocates nothing), body reads inside them, and the
// surface normal of a ray hit. Everything here is internal: games see BdvEngine.Physics3D only, never a Jolt type.
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

internal static unsafe partial class JoltNative
{
    private const string Lib = "joltc";

    // ── contact listener (procs are GLOBAL in joltc; a listener instance carries its user data: the world's slot) ──
    [StructLayout(LayoutKind.Sequential)]
    internal struct ContactListenerProcs
    {
        public delegate* unmanaged<nint, nint, nint, Vector3*, CollideShapeResult*, uint> OnContactValidate;
        public delegate* unmanaged<nint, nint, nint, nint, ContactSettings*, void> OnContactAdded;
        public delegate* unmanaged<nint, nint, nint, nint, ContactSettings*, void> OnContactPersisted;
        public delegate* unmanaged<nint, SubShapeIDPair*, void> OnContactRemoved;
    }

    [LibraryImport(Lib)] internal static partial void JPH_ContactListener_SetProcs(ContactListenerProcs* procs);
    [LibraryImport(Lib)] internal static partial nint JPH_ContactListener_Create(nint userData);
    [LibraryImport(Lib)] internal static partial void JPH_ContactListener_Destroy(nint listener);
    [LibraryImport(Lib)] internal static partial void JPH_PhysicsSystem_SetContactListener(nint system, nint listener);
    [LibraryImport(Lib)] internal static partial void JPH_PhysicsSystem_SetBodyActivationListener(nint system, nint listener);

    // ── character contact listener (also global procs; per-character instance with its slot as user data) ──
    [StructLayout(LayoutKind.Sequential)]
    internal struct CharacterContact   // JPH_CharacterContact (single precision): 120 bytes
    {
        public ulong Hash;               // 0
        public uint BodyB;               // 8
        public uint CharacterIDB;        // 12
        public uint SubShapeIDB;         // 16
        public Vector3 Position;         // 20
        public Vector3 LinearVelocity;   // 32
        public Vector3 ContactNormal;    // 44
        public Vector3 SurfaceNormal;    // 56
        public float Distance;           // 68
        public float Fraction;           // 72
        public int MotionTypeB;          // 76
        public byte IsSensorB;           // 80
        private byte _p0, _p1, _p2; private int _p3;
        public nint CharacterB;          // 88
        public ulong UserData;           // 96
        public nint Material;            // 104
        public byte HadCollision;        // 112
        public byte WasDiscarded;        // 113
        public byte CanPushCharacter;    // 114
        public byte IsBackFacingContact; // 115
        private int _p4;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CharacterContactSettingsN
    {
        public byte CanPushCharacter, CanReceiveImpulses;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CharacterListenerProcs
    {
        public delegate* unmanaged<nint, nint, nint, Vector3*, Vector3*, void> OnAdjustBodyVelocity;
        public delegate* unmanaged<nint, nint, CharacterContact*, byte> OnContactValidate;
        public delegate* unmanaged<nint, nint, CharacterContact*, byte> OnCharacterContactValidate;
        public delegate* unmanaged<nint, nint, CharacterContact*, CharacterContactSettingsN*, void> OnContactAdded;
        public delegate* unmanaged<nint, nint, CharacterContact*, CharacterContactSettingsN*, void> OnContactPersisted;
        public delegate* unmanaged<nint, nint, uint, uint, void> OnContactRemoved;
        public delegate* unmanaged<nint, nint, CharacterContact*, CharacterContactSettingsN*, void> OnCharacterContactAdded;
        public delegate* unmanaged<nint, nint, CharacterContact*, CharacterContactSettingsN*, void> OnCharacterContactPersisted;
        public delegate* unmanaged<nint, nint, uint, uint, void> OnCharacterContactRemoved;
        public delegate* unmanaged<nint, nint, uint, uint, void*, Vector3*, Vector3*, nint, Vector3*, Vector3*, void> OnContactSolve;
        public delegate* unmanaged<nint, nint, nint, uint, void*, Vector3*, Vector3*, nint, Vector3*, Vector3*, void> OnCharacterContactSolve;
    }

    [LibraryImport(Lib)] internal static partial void JPH_CharacterContactListener_SetProcs(CharacterListenerProcs* procs);
    [LibraryImport(Lib)] internal static partial nint JPH_CharacterContactListener_Create(nint userData);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterContactListener_Destroy(nint listener);
    [LibraryImport(Lib)] internal static partial nint JPH_CharacterVirtual_SetListener(nint character, nint listener);
    // (joltc takes the object layer BY VALUE here as in Update; JoltPhysicsSharp 2.26 declares StickToFloor / WalkStairs with a
    // reference, and SetShape with an extra dt: these are called directly)
    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool JPH_CharacterVirtual_SetShape(nint character, nint shape, float maxPenetrationDepth, uint layer, nint system, nint bodyFilter, nint shapeFilter);
    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool JPH_CharacterVirtual_StickToFloor(nint character, Vector3* stepDown, uint layer, nint system, nint bodyFilter, nint shapeFilter);
    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool JPH_CharacterVirtual_WalkStairs(nint character, float dt, Vector3* stepUp, Vector3* stepForward, Vector3* stepForwardTest, Vector3* stepDownExtra, uint layer, nint system, nint bodyFilter, nint shapeFilter);

    // ── body reads from a raw body pointer (inside callbacks / a read lock) ──
    [LibraryImport(Lib)] internal static partial uint JPH_Body_GetID(nint body);
    [LibraryImport(Lib)] internal static partial ulong JPH_Body_GetUserData(nint body);
    [LibraryImport(Lib)] internal static partial void JPH_Body_GetLinearVelocity(nint body, Vector3* v);
    [LibraryImport(Lib)] internal static partial void JPH_Body_GetPointVelocity(nint body, Vector3* point, Vector3* v);
    [LibraryImport(Lib)] internal static partial int JPH_Body_GetMotionType(nint body);
    [LibraryImport(Lib)] internal static partial nint JPH_Body_GetMotionProperties(nint body);
    [LibraryImport(Lib)] internal static partial float JPH_MotionProperties_GetInverseMassUnchecked(nint props);
    [LibraryImport(Lib)] internal static partial void JPH_Body_GetWorldSpaceSurfaceNormal(nint body, uint subShapeId, Vector3* position, Vector3* normal);
    [LibraryImport(Lib)] internal static partial nint JPH_Body_GetFixedToWorldBody();
    [LibraryImport(Lib)] internal static partial void JPH_Body_GetWorldSpaceBounds(nint body, BoundingBox* box);
    // (JoltPhysicsSharp 2.26's BodyInterface.ApplyBuoyancyImpulse passes the body id by reference where joltc takes it by value:
    // the body-level call under a write lock is used instead)
    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool JPH_Body_ApplyBuoyancyImpulse(nint body, Vector3* surfacePosition, Vector3* surfaceNormal, float buoyancy, float linearDrag, float angularDrag, Vector3* fluidVelocity, Vector3* gravity, float dt);

    // ── contact manifold ──
    [LibraryImport(Lib)] internal static partial void JPH_ContactManifold_GetWorldSpaceNormal(nint manifold, Vector3* n);
    [LibraryImport(Lib)] internal static partial uint JPH_ContactManifold_GetPointCount(nint manifold);
    [LibraryImport(Lib)] internal static partial float JPH_ContactManifold_GetPenetrationDepth(nint manifold);
    [LibraryImport(Lib)] internal static partial uint JPH_ContactManifold_GetSubShapeID1(nint manifold);
    [LibraryImport(Lib)] internal static partial uint JPH_ContactManifold_GetSubShapeID2(nint manifold);
    [LibraryImport(Lib)] internal static partial void JPH_ContactManifold_GetWorldSpaceContactPointOn1(nint manifold, uint index, Vector3* p);
    [LibraryImport(Lib)] internal static partial void JPH_ContactManifold_GetWorldSpaceContactPointOn2(nint manifold, uint index, Vector3* p);

    // ── a few BodyInterface calls taken straight (the hot loops: transforms of tracked bodies) ──
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_GetPosition(nint bi, uint id, Vector3* p);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_GetRotation(nint bi, uint id, Quaternion* q);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_GetLinearAndAngularVelocity(nint bi, uint id, Vector3* v, Vector3* w);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_AddImpulse2(nint bi, uint id, Vector3* impulse, Vector3* point);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_AddImpulse(nint bi, uint id, Vector3* impulse);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_AddAngularImpulse(nint bi, uint id, Vector3* impulse);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_MoveKinematic(nint bi, uint id, Vector3* p, Quaternion* q, float dt);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_GetCenterOfMassPosition(nint bi, uint id, Vector3* p);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_GetPointVelocity(nint bi, uint id, Vector3* point, Vector3* v);
    [LibraryImport(Lib)][return: MarshalAs(UnmanagedType.U1)] internal static partial bool JPH_BodyInterface_IsActive(nint bi, uint id);
    [LibraryImport(Lib)] internal static partial void JPH_BodyInterface_ActivateBody(nint bi, uint id);

    // ── job system bridge (Jolt's jobs on a host executor; see JoltRuntime.CreateJobSystem) ──
    [StructLayout(LayoutKind.Sequential)]
    internal struct JobSystemConfig
    {
        public nint Context;
        public delegate* unmanaged<nint, delegate* unmanaged<nint, void>, nint, void> QueueJob;
        public delegate* unmanaged<nint, delegate* unmanaged<nint, void>, void**, uint, void> QueueJobs;
        public uint MaxConcurrency;
        public uint MaxBarriers;
    }
    [LibraryImport(Lib)] internal static partial nint JPH_JobSystemCallback_Create(JobSystemConfig* config);
    [LibraryImport(Lib)] internal static partial void JPH_JobSystem_Destroy(nint jobSystem);
    [LibraryImport(Lib)] internal static partial int JPH_PhysicsSystem_Update(nint system, float dt, int collisionSteps, nint jobSystem);

    // ── filters (procs global like the listeners; one native filter object per thread, its user data a FilterState) ──
    [StructLayout(LayoutKind.Sequential)]
    internal struct FilterState
    {
        public uint Mask, Group, Broad, IgnoreA, IgnoreB, IgnoreC;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct ObjectLayerFilterProcs
    {
        public delegate* unmanaged<nint, uint, byte> ShouldCollide;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct BroadPhaseLayerFilterProcs
    {
        public delegate* unmanaged<nint, byte, byte> ShouldCollide;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct BodyFilterProcs
    {
        public delegate* unmanaged<nint, uint, byte> ShouldCollide; public delegate* unmanaged<nint, nint, byte> ShouldCollideLocked;
    }
    [LibraryImport(Lib)] internal static partial void JPH_ObjectLayerFilter_SetProcs(ObjectLayerFilterProcs* procs);
    [LibraryImport(Lib)] internal static partial nint JPH_ObjectLayerFilter_Create(nint userData);
    [LibraryImport(Lib)] internal static partial void JPH_BroadPhaseLayerFilter_SetProcs(BroadPhaseLayerFilterProcs* procs);
    [LibraryImport(Lib)] internal static partial nint JPH_BroadPhaseLayerFilter_Create(nint userData);
    [LibraryImport(Lib)] internal static partial void JPH_BodyFilter_SetProcs(BodyFilterProcs* procs);
    [LibraryImport(Lib)] internal static partial nint JPH_BodyFilter_Create(nint userData);

    // ── queries ──
    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool JPH_NarrowPhaseQuery_CastRay(nint query, Vector3* origin, Vector3* direction, RayCastResult* hit, nint broadFilter, nint layerFilter, nint bodyFilter);
    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool JPH_NarrowPhaseQuery_CastShape2(nint query, nint shape, Matrix4x4* worldTransform, Vector3* direction, void* settings, Vector3* baseOffset, int collector,
        delegate* unmanaged<nint, ShapeCastResult*, void> callback, nint userData, nint broadFilter, nint layerFilter, nint bodyFilter, nint shapeFilter);
    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool JPH_NarrowPhaseQuery_CollideShape2(nint query, nint shape, Vector3* scale, Matrix4x4* comTransform, void* settings, Vector3* baseOffset, int collector,
        delegate* unmanaged<nint, CollideShapeResult*, void> callback, nint userData, nint broadFilter, nint layerFilter, nint bodyFilter, nint shapeFilter);
    [LibraryImport(Lib)] internal static partial void JPH_ShapeCastSettings_Init(void* settings);
    [LibraryImport(Lib)] internal static partial void JPH_CollideShapeSettings_Init(void* settings);
    [LibraryImport(Lib)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static partial bool JPH_BroadPhaseQuery_CollideAABox(nint query, BoundingBox* box, delegate* unmanaged<nint, uint, float> callback, nint userData, nint broadFilter, nint layerFilter);

    // ── the character pass, straight to joltc ──
    [LibraryImport(Lib)] internal static partial void JPH_CharacterVirtual_Update(nint character, float dt, uint layer, nint system, nint bodyFilter, nint shapeFilter);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterVirtual_UpdateGroundVelocity(nint character);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterVirtual_GetPosition(nint character, Vector3* p);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterVirtual_SetPosition(nint character, Vector3* p);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterVirtual_GetLinearVelocity(nint character, Vector3* v);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterVirtual_SetLinearVelocity(nint character, Vector3* v);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterVirtual_CancelVelocityTowardsSteepSlopes(nint character, Vector3* desired, Vector3* result);
    [LibraryImport(Lib)][return: MarshalAs(UnmanagedType.U1)] internal static partial bool JPH_CharacterVirtual_CanWalkStairs(nint character, Vector3* v);
    [LibraryImport(Lib)] internal static partial int JPH_CharacterBase_GetGroundState(nint character);
    [LibraryImport(Lib)] internal static partial uint JPH_CharacterBase_GetGroundBodyId(nint character);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterBase_GetGroundNormal(nint character, Vector3* n);
    [LibraryImport(Lib)] internal static partial void JPH_CharacterBase_GetGroundPosition(nint character, Vector3* p);   // [wyrdmark-terrain]
    [LibraryImport(Lib)] internal static partial void JPH_CharacterBase_GetGroundVelocity(nint character, Vector3* v);
    [LibraryImport(Lib)][return: MarshalAs(UnmanagedType.U1)] internal static partial bool JPH_CharacterBase_IsSupported(nint character);

    private static int _resolver;
    /// <summary>This assembly's "joltc" resolves to the very library JoltPhysicsSharp loaded (one copy of joltc's global state:
    /// the listener procs set here are the ones the binding's system calls).</summary>
    internal static void BindLibrary()
    {
        if (Interlocked.Exchange(ref _resolver, 1) != 0)
            return;
        NativeLibrary.SetDllImportResolver(typeof(JoltNative).Assembly, static (name, asm, path) =>
        {
            if (name != Lib)
                return 0;
            return NativeLibrary.TryLoad(Lib, typeof(Foundation).Assembly, path, out var h) ? h
                 : NativeLibrary.TryLoad(Lib, asm, path, out h) ? h : 0;
        });
    }
}

/// <summary>Process-wide Jolt start-up: the allocator/factory (<c>Foundation.Init</c>), the trace and assert handlers, the
/// resolver, the listener procs. Idempotent and thread-safe; every <see cref="PhysicsWorld3D"/> calls it.</summary>
internal static class JoltRuntime
{
    private static readonly object _lock = new();
    private static volatile bool _ready;
    internal static string? LastTrace;

    internal static void EnsureInit()
    {
        if (_ready)
            return;
        lock (_lock)
        {
            if (_ready)
                return;
            JoltNative.BindLibrary();
            if (!Foundation.Init(false))
                throw new InvalidOperationException("[physics3d] Jolt failed to initialise (joltc)");
            // the binding sets its own (global) filter procs when its filter types initialise: run those first, ours after
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(ObjectLayerFilter).TypeHandle);
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(BroadPhaseLayerFilter).TypeHandle);
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(BodyFilter).TypeHandle);
            NativeFilters.SetProcs();
            Foundation.SetTraceHandler(static msg => { LastTrace = msg; Console.Error.WriteLine("[physics3d] jolt: " + msg); });
            Foundation.SetAssertFailureHandler(static (expr, msg, file, line) =>
            {
                Console.Error.WriteLine($"[physics3d] jolt assert: {expr} {msg} ({file}:{line})");
                return false;   // don't break into a debugger
            });
            _ready = true;
        }
    }

    /// <summary>The worker count Jolt's job system gets: the engine's own worker count (processors − 1, ≤ 15; <c>BDV_JOBS</c>
    /// overrides it, 0 = everything on the calling thread), so physics and <see cref="Jobs"/> size themselves alike.</summary>
    internal static int DefaultThreads()
    {
        int n = Math.Clamp(Environment.ProcessorCount - 1, 0, 15);
        if (int.TryParse(Environment.GetEnvironmentVariable("BDV_JOBS"), out int env))
            n = Math.Clamp(env, 0, 63);
        if (int.TryParse(Environment.GetEnvironmentVariable("BDV_PHYSICS_THREADS"), out int p))
            n = Math.Clamp(p, 0, 63);
        return n;
    }
}

/// <summary>The engine's query filters as native joltc filter objects (one set per thread, never shared): the procs are pure
/// functions over the thread's <see cref="JoltNative.FilterState"/> — no managed object, no lookup, no allocation per test.</summary>
internal sealed unsafe class NativeFilters
{
    public readonly JoltNative.FilterState* State;
    public readonly nint Layer, Broad, Bodies;
    private NativeFilters()
    {
        State = (JoltNative.FilterState*)NativeMemory.AllocZeroed((nuint)sizeof(JoltNative.FilterState));
        Layer = JoltNative.JPH_ObjectLayerFilter_Create((nint)State);
        Broad = JoltNative.JPH_BroadPhaseLayerFilter_Create((nint)State);
        Bodies = JoltNative.JPH_BodyFilter_Create((nint)State);
    }
    [ThreadStatic] private static NativeFilters? t_f;
    public static NativeFilters Current => t_f ??= new NativeFilters();   // (per thread for the process's lifetime: a few dozen bytes)

    public void Set(uint mask, uint group, uint broad, uint ignoreA = 0xFFFFFFFF, uint ignoreB = 0xFFFFFFFF, uint ignoreC = 0xFFFFFFFF)
    {
        var s = State;
        s->Mask = mask;
        s->Group = group;
        s->Broad = broad;
        s->IgnoreA = ignoreA;
        s->IgnoreB = ignoreB;
        s->IgnoreC = ignoreC;
    }

    private static JoltNative.ObjectLayerFilterProcs* s_ol;
    private static JoltNative.BroadPhaseLayerFilterProcs* s_bp;
    private static JoltNative.BodyFilterProcs* s_bf;
    internal static void SetProcs()
    {
        s_ol = (JoltNative.ObjectLayerFilterProcs*)NativeMemory.AllocZeroed((nuint)sizeof(JoltNative.ObjectLayerFilterProcs));
        s_bp = (JoltNative.BroadPhaseLayerFilterProcs*)NativeMemory.AllocZeroed((nuint)sizeof(JoltNative.BroadPhaseLayerFilterProcs));
        s_bf = (JoltNative.BodyFilterProcs*)NativeMemory.AllocZeroed((nuint)sizeof(JoltNative.BodyFilterProcs));
        s_ol->ShouldCollide = &LayerOk;
        s_bp->ShouldCollide = &BroadOk;
        s_bf->ShouldCollide = &BodyOk;
        s_bf->ShouldCollideLocked = &BodyOkLocked;
        JoltNative.JPH_ObjectLayerFilter_SetProcs(s_ol);
        JoltNative.JPH_BroadPhaseLayerFilter_SetProcs(s_bp);
        JoltNative.JPH_BodyFilter_SetProcs(s_bf);
    }
    [UnmanagedCallersOnly]
    private static byte LayerOk(nint ctx, uint layer)
    {
        var s = (JoltNative.FilterState*)ctx;
        if ((layer & 0xFFFF & s->Mask) == 0)
            return 0;
        return (byte)(s->Group == 0 || ((layer >> 16) & s->Group) != 0 ? 1 : 0);
    }
    [UnmanagedCallersOnly] private static byte BroadOk(nint ctx, byte layer) => (byte)((((JoltNative.FilterState*)ctx)->Broad >> layer) & 1);
    [UnmanagedCallersOnly]
    private static byte BodyOk(nint ctx, uint id)
    {
        var s = (JoltNative.FilterState*)ctx;
        return (byte)(id != s->IgnoreA && id != s->IgnoreB && id != s->IgnoreC ? 1 : 0);
    }
    [UnmanagedCallersOnly]
    private static byte BodyOkLocked(nint ctx, nint body)
    {
        var s = (JoltNative.FilterState*)ctx;
        uint id = JoltNative.JPH_Body_GetID(body);
        return (byte)(id != s->IgnoreA && id != s->IgnoreB && id != s->IgnoreC ? 1 : 0);
    }
}
