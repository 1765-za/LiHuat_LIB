using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.StarBlood;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace LihuatLib.Mechanisms
{
    public static class PointerAccessProtection
    {
        private static readonly HashSet<MethodInfo> registered = new HashSet<MethodInfo>();
        private static readonly List<Func<object, bool>> handlers = new List<Func<object, bool>>();
        private static readonly ConcurrentDictionary<Type, FieldInfo[]> structRefFields = new();
        // Plain FieldInfo lookups only (zero DynamicMethod emission in .cctor).
        private const BindingFlags NonPublicInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static readonly FieldInfo healthTrackerPawnField = typeof(Pawn_HealthTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo jobTrackerPawnField = typeof(Pawn_JobTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo stanceTrackerPawnField = typeof(Pawn_StanceTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo abilityTrackerPawnField = typeof(Pawn_AbilityTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo geneTrackerPawnField = typeof(Pawn_GeneTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo needsTrackerPawnField = typeof(Pawn_NeedsTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo inventoryTrackerPawnField = typeof(Pawn_InventoryTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo recordsTrackerPawnField = typeof(Pawn_RecordsTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo storyTrackerPawnField = typeof(Pawn_StoryTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo carryTrackerPawnField = typeof(Pawn_CarryTracker).GetField("pawn", NonPublicInstance);
        private static readonly FieldInfo pathFollowerPawnField = typeof(Pawn_PathFollower).GetField("pawn", NonPublicInstance);
        private static readonly Assembly coreLibAssembly = typeof(object).Assembly;
        public static long Rejected { get; private set; }

        internal static void Install()
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.NativeProtection) return;
            MethodInfo alloc1 = AccessTools.Method(typeof(GCHandle), nameof(GCHandle.Alloc), new[] { typeof(object) });
            if (alloc1 != null)
            {
                PatchIntegrity.RegisterProtectedHub(alloc1);
                NativeIlGuards.Guard(alloc1, AccessTools.Method(typeof(PointerAccessProtection), nameof(RequireHandleAlloc1)), 0);
            }
            MethodInfo alloc2 = AccessTools.Method(typeof(GCHandle), nameof(GCHandle.Alloc), new[] { typeof(object), typeof(GCHandleType) });
            if (alloc2 != null)
            {
                PatchIntegrity.RegisterProtectedHub(alloc2);
                NativeIlGuards.Guard(alloc2, AccessTools.Method(typeof(PointerAccessProtection), nameof(RequireHandleAlloc2)), 0, 1);
            }
            MethodInfo setTarget = typeof(GCHandle).GetProperty(nameof(GCHandle.Target))?.GetSetMethod(true);
            if (setTarget != null)
            {
                PatchIntegrity.RegisterProtectedHub(setTarget);
                NativeIlGuards.Guard(setTarget, AccessTools.Method(typeof(PointerAccessProtection), nameof(RequireHandleSetTarget)), 1);
            }
            MethodInfo toIntPtr = AccessTools.Method(typeof(GCHandle), nameof(GCHandle.ToIntPtr), new[] { typeof(GCHandle) });
            if (toIntPtr != null)
            {
                PatchIntegrity.RegisterProtectedHub(toIntPtr);
                NativeIlGuards.Guard(toIntPtr, AccessTools.Method(typeof(PointerAccessProtection), nameof(RequireHandlePointer)), 0);
            }
            MethodInfo makeTypedRef = AccessTools.Method(typeof(TypedReference), nameof(TypedReference.MakeTypedReference),
                new[] { typeof(object), typeof(FieldInfo[]) });
            if (makeTypedRef != null)
            {
                PatchIntegrity.RegisterProtectedHub(makeTypedRef);
                NativeIlGuards.Guard(makeTypedRef, AccessTools.Method(typeof(PointerAccessProtection), nameof(RequireTypedRefTarget)), 0);
            }
            ObjectAddressBoundary.Install();
            MarshalAccessBoundary.Install();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Register(MethodInfo handler)
        {
            if (!LihuatLib.Configuration.HighMechanismPolicy.NativeProtection) return;
            CodePublicationAuthority.RequireCaller();
            CodePublicationAuthority.RequireBlueprint(handler);
            handler = MethodIdentity.Declaration(handler);
            if (registered.Contains(handler)) return;
            var callback = (Func<object, bool>)GeneratedIntegrity.Create(handler).CreateDelegate(typeof(Func<object, bool>));
            handlers.Add(callback);
            registered.Add(handler);
        }

        private static void RequireHandleAlloc1(object target) => RequireHandleTarget(target);

        private static void RequireHandleAlloc2(object target, GCHandleType type)
        {
            if (type == GCHandleType.Pinned) RequireAccess(target);
            else RequireHandleTarget(target);
        }

        private static void RequireHandleSetTarget(object target) => RequireHandleTarget(target);

        private static void RequireTypedRefTarget(object target) => RequireHandleTarget(target);

        private static void RequireHandlePointer(GCHandle handle) => RequireHandlePointerCore(handle);

        private static void RequireHandlePointerCore(GCHandle handle)
        {
            if (!handle.IsAllocated) return;
            object target;
            try { target = handle.Target; }
            catch { return; }
            RequireHandleTarget(target);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void RequireHandleTarget(object target)
        {
            if (target == null || target is string || target is Delegate || target is byte[]) return;
            if (ExecutableWriteProtection.IsWriting || ScannerSuppressionRegistry.IsInternalRead) return;
            if (target is GCHandle nested)
            {
                RequireHandlePointerCore(nested);
                return;
            }
            Type targetType = target.GetType();
            if (ReferenceEquals(targetType.Assembly, coreLibAssembly)
                && target is not Array && !targetType.IsGenericType)
                return;
            if (!IsProtectedTarget(target)) return;
            Assembly caller = ScannerSuppressionRegistry.FindExternalCaller(out _);
            if (caller == null) return;
            Rejected++;
            ScannerSuppressionRegistry.RecordViolation(caller, TamperKind.NativeObjectEscape, detail: targetType.FullName);
            throw new UnauthorizedAccessException("Cannot expose the native handle of a protected object.");
        }

        internal static bool IsProtectedTarget(object target)
        {
            if (target == null) return false;
            if (target is GCHandle handle)
            {
                if (!handle.IsAllocated) return false;
                try { return IsProtectedTarget(handle.Target); }
                catch { return false; }
            }
            if (Core.InfrastructureAssemblies.Contains(target.GetType().Assembly)) return true;
            if (target is Hediff hediff)
            {
                if (PinnedHediffs.Contains(hediff)) return true;
                if (hediff.pawn != null && PawnContinuity.Protects(hediff.pawn)) return true;
            }
            if (MarshalAccessBoundary.IsProtectedCollection(target)) return true;
            if (target is Array arr && MarshalAccessBoundary.IsProtectedBackingArray(arr)) return true;
            if (MapRegistryMutation.IsEngineCollection(target)) return true;
            if (target is Map || target is MapPawns || target is ListerThings || target is ThingGrid
                || target is DynamicDrawManager || target is TickManager || target is WorldPawns || target is Game)
                return true;
            if (target is ThingOwner owner)
            {
                if (owner.Owner is Map) return true;
                Pawn ownerPawn = ResolveThingHolderPawn(owner.Owner);
                if (ownerPawn != null && PawnContinuity.Protects(ownerPawn)) return true;
            }
            Pawn pawn = ResolveOwningPawn(target);
            if (pawn != null && PawnContinuity.Protects(pawn)) return true;
            for (int i = 0; i < handlers.Count; i++)
                if (!handlers[i](target)) return true;
            return false;
        }

        private static Pawn ResolveOwningPawn(object target)
        {
            if (target is Pawn direct) return direct;
            if (target is Corpse corpse) return corpse.InnerPawn;
            if (target is Pawn_HealthTracker health) return health.hediffSet?.pawn ?? healthTrackerPawnField?.GetValue(health) as Pawn;
            if (target is HediffSet hediffSet) return hediffSet.pawn;
            if (target is Pawn_MindState mind) return mind.pawn;
            if (target is Pawn_ApparelTracker apparel) return apparel.pawn;
            if (target is Pawn_EquipmentTracker equipment) return equipment.pawn;
            if (target is Pawn_JobTracker jobs) return jobTrackerPawnField?.GetValue(jobs) as Pawn;
            if (target is Pawn_StanceTracker stances) return stanceTrackerPawnField?.GetValue(stances) as Pawn;
            if (target is Pawn_AbilityTracker abilities) return abilityTrackerPawnField?.GetValue(abilities) as Pawn;
            if (target is Pawn_GeneTracker genes) return geneTrackerPawnField?.GetValue(genes) as Pawn;
            if (target is Pawn_NeedsTracker needs) return needsTrackerPawnField?.GetValue(needs) as Pawn;
            if (target is Pawn_InventoryTracker inv) return inventoryTrackerPawnField?.GetValue(inv) as Pawn;
            if (target is Pawn_RecordsTracker records) return recordsTrackerPawnField?.GetValue(records) as Pawn;
            if (target is Pawn_StoryTracker story) return storyTrackerPawnField?.GetValue(story) as Pawn;
            if (target is Pawn_CarryTracker carry) return carryTrackerPawnField?.GetValue(carry) as Pawn;
            if (target is Pawn_PathFollower pather) return pathFollowerPawnField?.GetValue(pather) as Pawn;
            if (target is ThingComp comp) return comp.parent as Pawn ?? (comp.parent is Corpse c ? c.InnerPawn : null);
            if (target is Ability ability) return ability.pawn;
            if (target is Gene gene) return gene.pawn;
            return LihuatGame.Current?.Subjects.Find(target)?.Subject.Pawn;
        }

        private static Pawn ResolveThingHolderPawn(IThingHolder holder) => holder switch
        {
            Pawn pawn => pawn,
            Corpse corpse => corpse.InnerPawn,
            Pawn_ApparelTracker apparel => apparel.pawn,
            Pawn_EquipmentTracker equipment => equipment.pawn,
            Pawn_InventoryTracker inv => inventoryTrackerPawnField?.GetValue(inv) as Pawn,
            Pawn_CarryTracker carry => carryTrackerPawnField?.GetValue(carry) as Pawn,
            _ => null
        };

        internal static void RequireStructGraphAccess(object boxed, int depth = 0)
        {
            if (boxed == null || depth > 4) return;
            if (boxed is GCHandle handle)
            {
                ObjectAddressBoundary.RequireGcHandleAccess(handle);
                return;
            }
            Type type = boxed.GetType();
            if (!type.IsValueType)
            {
                RequireAccess(boxed);
                return;
            }
            FieldInfo[] fields = structRefFields.GetOrAdd(type, static t =>
            {
                var found = new List<FieldInfo>();
                foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (ObjectAddressCalls.MayContainReferences(f.FieldType)) found.Add(f);
                }
                return found.Count == 0 ? Array.Empty<FieldInfo>() : found.ToArray();
            });
            for (int i = 0; i < fields.Length; i++)
            {
                object val = fields[i].GetValue(boxed);
                if (val == null) continue;
                if (fields[i].FieldType == typeof(GCHandle) && val is GCHandle nestedHandle)
                    ObjectAddressBoundary.RequireGcHandleAccess(nestedHandle);
                else if (fields[i].FieldType.IsValueType) RequireStructGraphAccess(val, depth + 1);
                else RequireAccess(val);
            }
        }

        internal static void RequireAccess(object target)
        {
            if (target == null || !IsProtectedTarget(target)) return;
            Rejected++;
            ScannerSuppressionRegistry.RecordCallerViolation(TamperKind.NativeObjectEscape, detail: target.GetType().FullName);
            // Returning null would let an unchecked native caller dereference an invalid address.
            throw new UnauthorizedAccessException("Cannot expose the native address of a protected object.");
        }
    }
}
