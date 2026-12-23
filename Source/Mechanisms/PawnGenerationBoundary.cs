using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using LihuatLib.Core;
using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class PawnGenerationBoundary
    {
        internal readonly struct CancellationScope : IDisposable
        {
            private readonly bool active;
            internal CancellationScope(bool active)
            {
                this.active = active;
                if (active)
                {
                    cancellationDepth++;
                    Interlocked.Increment(ref activeCancellationScopes);
                }
            }
            public void Dispose()
            {
                if (active && cancellationDepth > 0)
                {
                    cancellationDepth--;
                    Interlocked.Decrement(ref activeCancellationScopes);
                }
            }
        }

        internal readonly struct SuspendCancellationScope : IDisposable
        {
            private readonly int saved;
            internal SuspendCancellationScope(bool active)
            {
                if (active)
                {
                    int current = cancellationDepth;
                    if (current > 0)
                    {
                        saved = current;
                        cancellationDepth = 0;
                        Interlocked.Add(ref activeCancellationScopes, -current);
                    }
                    else saved = 0;
                }
                else saved = 0;
            }
            public void Dispose()
            {
                if (saved > 0)
                {
                    cancellationDepth += saved;
                    Interlocked.Add(ref activeCancellationScopes, saved);
                }
            }
        }

        [ThreadStatic] private static int cancellationDepth;
        private static int activeCancellationScopes;
        private const int SpawnerGateOrder = NativeIlGuards.GateOrder + 60;
        internal static long CancelledIncidents { get; private set; }
        internal static bool InCancellationScope
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Volatile.Read(ref activeCancellationScopes) > 0 && cancellationDepth > 0;
        }
        internal static void EnterCancellation()
        {
            cancellationDepth++;
            Interlocked.Increment(ref activeCancellationScopes);
        }
        internal static void ExitCancellation()
        {
            if (cancellationDepth > 0)
            {
                cancellationDepth--;
                Interlocked.Decrement(ref activeCancellationScopes);
            }
        }
        internal static void ThrowIfCancelling()
        {
            if (InCancellationScope) throw new RegenerationDeniedException();
        }

        internal static void Install()
        {
            // Combat callbacks can be nested inside a ticking pawn. Their callers do not
            // own the surrounding tick's cancellation contract.
            SuspendDuring(AccessTools.Method(typeof(Verb), "TryCastNextBurstShot"), nameof(BeginCombat));
            SuspendDuring(AccessTools.Method(typeof(Thing), nameof(Thing.TakeDamage)), nameof(BeginDamage));
            SuspendDuring(AccessTools.Method(typeof(Pawn_HealthTracker), nameof(Pawn_HealthTracker.ShouldBeDead)), nameof(BeginHealthQuery));
            var before = AccessTools.Method(typeof(PawnGenerationBoundary), nameof(BeforeGeneration));
            NativeIlGuards.Guard(AccessTools.Method(typeof(PawnGenerator), "GenerateNewPawnInternal"), before);
            NativeIlGuards.Guard(AccessTools.Method(typeof(PawnGenerator), "TryGenerateNewPawnInternal"), before);
            NativeIlGuards.Guard(AccessTools.Method(typeof(PawnGroupKindWorker), nameof(PawnGroupKindWorker.GeneratePawns),
                new[] { typeof(PawnGroupMakerParms), typeof(PawnGroupMaker), typeof(bool) }), before);
            NativeIlGuards.Guard(AccessTools.Method(typeof(ThingMaker), nameof(ThingMaker.MakeThing)),
                AccessTools.Method(typeof(PawnGenerationBoundary), nameof(BeforeThing)), 0);
            var allows = AccessTools.Method(typeof(PawnGenerationBoundary), nameof(AllowsGeneration));
            NativeIlGuards.Guard(AccessTools.Method(typeof(Hediff_Pregnant), nameof(Hediff_Pregnant.DoBirthSpawn)), allows);
            NativeIlGuards.Guard(AccessTools.Method(typeof(PregnancyUtility), nameof(PregnancyUtility.ApplyBirthOutcome)), allows);
            NativeIlGuards.Guard(AccessTools.Method(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.SpawnRandomWildAnimalAt)),
                AccessTools.Method(typeof(PawnGenerationBoundary), nameof(AdmitAttempt)));
            // Gate ticking and lifecycle pawn spawners before they allocate Lords, mutate state, or throw every tick.
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompPawnSpawnOnWakeup), "Spawn"), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompSpawnerPawn), "TrySpawnPawn"), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompHatcher), nameof(CompHatcher.Hatch)), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompMechCarrier), nameof(CompMechCarrier.TrySpawnPawns)), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompMechGestatorTank), "Trigger"), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompMechhiveAssembler), "SpawnMech"), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompSpawnsRevenant), nameof(CompSpawnsRevenant.CompTickRare)), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompSpawnPawnOnDestroyed), nameof(CompSpawnPawnOnDestroyed.PostDestroy)), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompSpawnPawnsOnDamaged), nameof(CompSpawnPawnsOnDamaged.PostPostApplyDamage)), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompDreadmeld), nameof(CompDreadmeld.PostPostApplyDamage)), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(CompFleshmassHeart), "SpawnFleshBeast"), allows);
            NativeIlGuards.Scoped(AccessTools.DeclaredMethod(typeof(TunnelHiveSpawner), "Spawn"),
                AccessTools.Method(typeof(PawnGenerationBoundary), nameof(BeginHiveSpawn)), new[] { 0 },
                AccessTools.Method(typeof(PawnGenerationBoundary), nameof(EndHiveSpawn)), new[] { 0 });
            NativeIlGuards.Guard(AccessTools.DeclaredMethod(typeof(Building_Trap), nameof(Building_Trap.Spring)),
                AccessTools.Method(typeof(PawnGenerationBoundary), nameof(AllowTrapSpring)), 0);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(Building_TrapReleaseEntity), "SpringSub"), allows);
            GuardGeneration(AccessTools.DeclaredMethod(typeof(HediffComp_FleshbeastEmerge), "TentacleAttack"), allows);
            MethodInfo incident = AccessTools.Method(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute));
            NativeIlGuards.RegisterTransform(incident, typeof(PawnGenerationBoundary).FullName, NativeIlGuards.ScopeOrder,
                body => CatchCancellation(incident, body));
            MethodInfo leader = AccessTools.Method(typeof(Faction), nameof(Faction.TryGenerateNewLeader));
            NativeIlGuards.RegisterTransform(leader, typeof(PawnGenerationBoundary).FullName, NativeIlGuards.ScopeOrder,
                body => CatchCancellation(leader, body, false));
            FieldWriteProtection.Register(AccessTools.Method(typeof(PawnAdmissionWrites), nameof(PawnAdmissionWrites.Allows)));
            FieldWriteProtection.RegisterAddress(AccessTools.Method(typeof(PawnAdmissionWrites), nameof(PawnAdmissionWrites.AllowsAddress)), absorbOnDeny: true);
        }

        private static void GuardGeneration(MethodInfo method, MethodInfo allows)
        {
            if (method == null) return;
            NativeIlGuards.RegisterTransform(method, typeof(PawnGenerationBoundary).FullName + ".SpawnerGate",
                SpawnerGateOrder, body => IndependentIl.Guard(method, body, allows, Array.Empty<int>()));
        }

        private static void SuspendDuring(MethodInfo method, string enter)
        {
            MethodInfo begin = AccessTools.DeclaredMethod(typeof(PawnGenerationBoundary), enter);
            MethodInfo end = AccessTools.DeclaredMethod(typeof(PawnGenerationBoundary), nameof(EndCombat));
            // The verb's own control scope must stay nested inside this boundary.
            NativeIlGuards.RegisterTransform(method, typeof(PawnGenerationBoundary).FullName + ".Combat",
                NativeIlGuards.ScopeOrder + 50, body => IlBoundaryEmitter.Scope(method, body, begin, Array.Empty<int>(), end, Array.Empty<int>()));
        }

        private static bool BeginCombat(out SuspendCancellationScope scope)
        {
            scope = new SuspendCancellationScope(InCancellationScope);
            return true;
        }
        private static bool BeginDamage(out SuspendCancellationScope scope, ref DamageWorker.DamageResult result)
            => BeginCombat(out scope);
        private static bool BeginHealthQuery(out SuspendCancellationScope scope, ref bool result)
            => BeginCombat(out scope);
        private static void EndCombat(SuspendCancellationScope scope) => scope.Dispose();

        private static bool AllowsGeneration() => LihuatGame.Current?.Lifecycle.AllowsGeneration() != false;

        private static bool AllowTrapSpring(Building_Trap trap) => trap is not Building_TrapReleaseEntity || AllowsGeneration();

        private static bool BeginHiveSpawn(TunnelHiveSpawner spawner, out float? points)
        {
            // The tunnel is already gone. Keep its hive and quest tags even when insects cannot spawn.
            points = null;
            if (spawner.insectsPoints > 0f && !AllowsGeneration())
            {
                points = spawner.insectsPoints;
                spawner.insectsPoints = 0f;
            }
            return true;
        }

        private static void EndHiveSpawn(TunnelHiveSpawner spawner, float? points)
        {
            if (points.HasValue) spawner.insectsPoints = points.Value;
        }
        private static bool AdmitAttempt() => LihuatGame.Current?.Regeneration.TryAdmitGeneration() != false;
        private static void BeforeGeneration() => LihuatGame.Current?.Regeneration.BeforeGeneration();
        private static void BeforeThing(ThingDef def)
        {
            if (typeof(Pawn).IsAssignableFrom(def.thingClass)) BeforeGeneration();
        }
        private static void Cancelled() => CancelledIncidents++;

        internal static DynamicMethod WrapCancellationScope(MethodInfo original, MethodInfo continuation)
        {
            DynamicMethod wrapper = IndependentIl.New(original);
            wrapper.InitLocals = true;
            ILGenerator il = wrapper.GetILGenerator();
            LocalBuilder result = original.ReturnType == typeof(void) ? null : il.DeclareLocal(original.ReturnType);
            il.Emit(OpCodes.Call, GeneratedIntegrity.Create(AccessTools.Method(typeof(PawnGenerationBoundary), nameof(EnterCancellation))));
            il.BeginExceptionBlock();
            for (int i = 0; i < IndependentIl.Parameters(original).Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, continuation);
            if (result != null) il.Emit(OpCodes.Stloc, result);
            il.BeginFinallyBlock();
            il.Emit(OpCodes.Call, GeneratedIntegrity.Create(AccessTools.Method(typeof(PawnGenerationBoundary), nameof(ExitCancellation))));
            il.EndExceptionBlock();
            if (result != null) il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
            return wrapper;
        }

        private static DynamicMethod CatchCancellation(MethodInfo original, MethodInfo continuation, bool countIncident = true)
        {
            DynamicMethod wrapper = IndependentIl.New(original);
            wrapper.InitLocals = true;
            ILGenerator il = wrapper.GetILGenerator();
            LocalBuilder result = il.DeclareLocal(typeof(bool));
            il.Emit(OpCodes.Call, GeneratedIntegrity.Create(AccessTools.Method(typeof(PawnGenerationBoundary), nameof(EnterCancellation))));
            il.BeginExceptionBlock();
            il.BeginExceptionBlock();
            for (int i = 0; i < IndependentIl.Parameters(original).Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
            il.Emit(OpCodes.Call, continuation);
            il.Emit(OpCodes.Stloc, result);
            il.BeginCatchBlock(typeof(RegenerationDeniedException));
            il.Emit(OpCodes.Pop);
            if (countIncident) il.Emit(OpCodes.Call, GeneratedIntegrity.Create(AccessTools.Method(typeof(PawnGenerationBoundary), nameof(Cancelled))));
            il.EndExceptionBlock();
            il.BeginFinallyBlock();
            il.Emit(OpCodes.Call, GeneratedIntegrity.Create(AccessTools.Method(typeof(PawnGenerationBoundary), nameof(ExitCancellation))));
            il.EndExceptionBlock();
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
            return wrapper;
        }
    }
}
