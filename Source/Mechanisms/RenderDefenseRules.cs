using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Core;
using RimWorld;
using UnityEngine;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RenderDefenseRules
    {
        private static readonly ConcurrentDictionary<Assembly, bool> builtInTrusted = new();
        private static readonly ConcurrentDictionary<Assembly, bool> strictVanillaTrusted = new();
        private static readonly Assembly gameAssembly = typeof(Pawn).Assembly;
        private static readonly Assembly unityAssembly = typeof(Graphics).Assembly;
        private static readonly Assembly waylithAssembly = typeof(Waylith.Rendering.MeshDrawSubmission).Assembly;
        private static readonly Assembly harmonyAssembly = typeof(Harmony).Assembly;
        private static readonly Assembly entryAssembly = Assembly.GetEntryAssembly();
        private static readonly Assembly coreLibAssembly = typeof(object).Assembly;
        private static readonly Assembly selfAssembly = typeof(RenderDefenseRules).Assembly;
        private static readonly AccessTools.FieldRef<TemporaryThingDrawer, List<TemporaryThingDrawable>> temporaryDrawables =
            ResolveTemporaryDrawables();

        private static AccessTools.FieldRef<TemporaryThingDrawer, List<TemporaryThingDrawable>> ResolveTemporaryDrawables()
        {
            FieldInfo field = AccessTools.Field(typeof(TemporaryThingDrawer), "drawables");
            return field != null ? AccessTools.FieldRefAccess<TemporaryThingDrawer, List<TemporaryThingDrawable>>(field) : null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsTrustedHost(object host) => host == null || IsTrustedAssembly(host.GetType().Assembly);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsTrustedAssembly(Assembly assembly)
        {
            if (assembly == null) return true;
            if (InfrastructureAssemblies.Contains(assembly)) return true;
            return builtInTrusted.GetOrAdd(assembly, static asm => EvaluateBuiltInTrust(asm));
        }

        private static bool EvaluateBuiltInTrust(Assembly assembly)
        {
            if (assembly == gameAssembly || assembly == unityAssembly || assembly == waylithAssembly || assembly == harmonyAssembly)
                return true;
            string name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name)) return false;
            if (name.Equals("Assembly-CSharp-firstpass", StringComparison.OrdinalIgnoreCase)
                || name.Equals("RimWorldWaylith.PrepatcherCompat", StringComparison.OrdinalIgnoreCase)
                || name.Equals("0LihuatLoading", StringComparison.OrdinalIgnoreCase)
                || name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
                || name.Equals("netstandard", StringComparison.OrdinalIgnoreCase))
                return true;
            return name.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("UnityStubs", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Waylith", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("MonoMod", StringComparison.OrdinalIgnoreCase);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsHeldBy(Thing child, Thing container)
        {
            if (child == null || container == null) return false;
            if (ReferenceEquals(child, container)) return true;
            IThingHolder holder = child.ParentHolder;
            for (int depth = 0; holder != null && depth < 8; depth++)
            {
                if (ReferenceEquals(holder, container)) return true;
                holder = holder.ParentHolder;
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsHardSuppressedPawn(Pawn pawn)
        {
            if (pawn == null) return false;
            return RenderDefenseRegistry.IsThingSuppressed(pawn)
                || ErasureObservers.Contains(pawn)
                || pawn.Discarded
                || pawn.markedForDiscard;
        }

        internal static bool AllowsPawnRender(Pawn pawn, bool countAsBlocked = true)
        {
            if (pawn == null) return true;
            if (IsHardSuppressedPawn(pawn))
            {
                DenyPawn(pawn, countAsBlocked);
                return false;
            }
            bool allowedPortrait = RenderDefenseScope.IsAllowedPortrait(pawn);
            if ((PawnLife.Dead(pawn) || pawn.Destroyed)
                && !RenderDefenseScope.IsAllowedCorpse(pawn)
                && !allowedPortrait)
            {
                DenyPawn(pawn, countAsBlocked);
                return false;
            }
            if (!allowedPortrait && BlocksCrossMapOrProxyPawn(pawn, countAsBlocked))
                return false;
            return true;
        }

        private static bool BlocksCrossMapOrProxyPawn(Pawn pawn, bool countAsBlocked)
        {
            Map renderMap = RenderDefenseScope.ActiveRenderMap;
            if (renderMap != null)
            {
                Map pawnMap = pawn.MapHeld;
                if (pawnMap != null && !ReferenceEquals(pawnMap, renderMap))
                {
                    RenderDefenseRegistry.RecordBlockedCrossMapDraw();
                    DenyPawn(pawn, countAsBlocked);
                    return true;
                }
                if (pawnMap == null && !RenderDefenseScope.IsInTrustedThingComp
                    && (RenderDefenseScope.HasUntrustedHost || RenderDefenseScope.IsInUntrustedOuterThing))
                {
                    RenderDefenseRegistry.RecordBlockedCrossMapDraw();
                    DenyPawn(pawn, countAsBlocked);
                    return true;
                }
            }
            Thing outer = RenderDefenseScope.ActiveOuterThing;
            if (outer != null && !IsHeldBy(pawn, outer) && !RenderDefenseScope.IsInTrustedThingComp
                && (RenderDefenseScope.IsInUntrustedOuterThing || RenderDefenseScope.HasUntrustedHost))
            {
                RenderDefenseRegistry.RecordBlockedProxyDraw();
                DenyPawn(pawn, countAsBlocked);
                return true;
            }
            return false;
        }

        internal static bool AllowsCorpseRender(Corpse corpse)
        {
            if (corpse == null) return true;
            if (RenderDefenseRegistry.IsThingSuppressed(corpse) || corpse.Destroyed || corpse.Discarded)
            {
                DenyCorpse(corpse);
                return false;
            }
            Map renderMap = RenderDefenseScope.ActiveRenderMap;
            if (renderMap != null)
            {
                Map corpseMap = corpse.MapHeld;
                if (corpseMap != null && !ReferenceEquals(corpseMap, renderMap))
                {
                    RenderDefenseRegistry.RecordBlockedCrossMapDraw();
                    DenyCorpse(corpse);
                    return false;
                }
            }
            Pawn inner = corpse.InnerPawn;
            if (inner != null && IsHardSuppressedPawn(inner))
            {
                DenyCorpse(corpse);
                return false;
            }
            if (!corpse.Spawned && corpse.holdingOwner == null && RenderDefenseScope.HasUntrustedHost)
            {
                DenyCorpse(corpse);
                return false;
            }
            return true;
        }

        internal static bool AllowsPortraitRender(Pawn pawn)
        {
            if (pawn == null) return true;
            if (IsHardSuppressedPawn(pawn))
            {
                DenyPawn(pawn, countAsBlocked: true);
                return false;
            }
            if ((PawnLife.Dead(pawn) || pawn.Destroyed) && RenderDefenseScope.IsInUntrustedMap3DHost)
            {
                DenyPawn(pawn, countAsBlocked: true);
                return false;
            }
            if (BlocksCrossMapOrProxyPawn(pawn, countAsBlocked: true))
                return false;
            return true;
        }

        internal static bool AllowsThingRender(Thing thing, bool countAsBlocked = true)
        {
            if (thing == null) return true;
            if (thing is Pawn pawn) return AllowsPawnRender(pawn, countAsBlocked);
            if (thing is Corpse corpse) return AllowsCorpseRender(corpse);
            if (RenderDefenseRegistry.IsThingSuppressed(thing) || thing.Destroyed || thing.Discarded)
            {
                DenyThing(thing, countAsBlocked);
                return false;
            }
            Map renderMap = RenderDefenseScope.ActiveRenderMap;
            if (renderMap != null)
            {
                Map thingMap = thing.MapHeld;
                if (thingMap != null && !ReferenceEquals(thingMap, renderMap))
                {
                    RenderDefenseRegistry.RecordBlockedCrossMapDraw();
                    DenyThing(thing, countAsBlocked);
                    return false;
                }
            }
            if (thing is Mote mote && mote.link1.Linked && mote.link1.Target.HasThing)
            {
                Thing target = mote.link1.Target.Thing;
                if (target != null && !ReferenceEquals(target, mote))
                {
                    if (target is Pawn linkedPawn)
                    {
                        if (IsHardSuppressedPawn(linkedPawn))
                        {
                            DenyThing(mote, countAsBlocked);
                            return false;
                        }
                        if (renderMap != null && linkedPawn.MapHeld != null && !ReferenceEquals(linkedPawn.MapHeld, renderMap))
                        {
                            RenderDefenseRegistry.RecordBlockedCrossMapDraw();
                            DenyThing(mote, countAsBlocked);
                            return false;
                        }
                    }
                    else if (RenderDefenseRegistry.IsThingSuppressed(target) || target.Destroyed || target.Discarded)
                    {
                        DenyThing(mote, countAsBlocked);
                        return false;
                    }
                    else if (renderMap != null && target.MapHeld != null && !ReferenceEquals(target.MapHeld, renderMap))
                    {
                        RenderDefenseRegistry.RecordBlockedCrossMapDraw();
                        DenyThing(mote, countAsBlocked);
                        return false;
                    }
                }
            }
            return true;
        }

        internal static bool AllowsThingPrint(Thing thing)
        {
            if (thing == null) return true;
            if (thing is Pawn pawn)
            {
                if (!AllowsPawnRender(pawn, countAsBlocked: false))
                {
                    RenderDefenseRegistry.RecordBlockedPrint();
                    return false;
                }
                return true;
            }
            if (thing is Corpse corpse)
            {
                if (!AllowsCorpseRender(corpse))
                {
                    RenderDefenseRegistry.RecordBlockedPrint();
                    return false;
                }
                return true;
            }
            if (RenderDefenseRegistry.IsThingSuppressed(thing) || thing.Destroyed || thing.Discarded)
            {
                NotifyHostViolation(thing);
                RenderDefenseRegistry.RecordBlockedPrint();
                return false;
            }
            return true;
        }

        internal static bool AllowsDrawableRegistration(Thing thing)
        {
            if (thing == null) return true;
            if (thing is Pawn pawn)
            {
                if (IsHardSuppressedPawn(pawn) || PawnLife.Dead(pawn) || pawn.Destroyed)
                {
                    NotifyHostViolation(pawn);
                    RenderDefenseRegistry.RecordBlockedDrawableRegistration();
                    return false;
                }
                return true;
            }
            if (thing is Corpse corpse)
            {
                if (RenderDefenseRegistry.IsThingSuppressed(corpse) || corpse.Destroyed || corpse.Discarded
                    || (corpse.InnerPawn != null && IsHardSuppressedPawn(corpse.InnerPawn)))
                {
                    NotifyHostViolation(corpse);
                    RenderDefenseRegistry.RecordBlockedDrawableRegistration();
                    return false;
                }
                return true;
            }
            if (RenderDefenseRegistry.IsThingSuppressed(thing) || thing.Destroyed || thing.Discarded)
            {
                NotifyHostViolation(thing);
                RenderDefenseRegistry.RecordBlockedDrawableRegistration();
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsVanillaRenderHost(object host) => host == null || IsVanillaRenderAssembly(host.GetType().Assembly);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsVanillaRenderAssembly(Assembly assembly)
        {
            if (assembly == null) return true;
            if (assembly == gameAssembly || assembly == unityAssembly || assembly == waylithAssembly
                || assembly == coreLibAssembly || (entryAssembly != null && assembly == entryAssembly))
                return true;
            return strictVanillaTrusted.GetOrAdd(assembly, static asm => EvaluateVanillaRenderAssembly(asm));
        }

        private static bool EvaluateVanillaRenderAssembly(Assembly assembly)
        {
            if (assembly == harmonyAssembly || assembly == selfAssembly || InfrastructureAssemblies.Contains(assembly))
                return false;
            string name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name)) return false;
            if (name.Equals("Assembly-CSharp-firstpass", StringComparison.OrdinalIgnoreCase)
                || name.Equals("RimWorldWaylith.PrepatcherCompat", StringComparison.OrdinalIgnoreCase)
                || name.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
                || name.Equals("netstandard", StringComparison.OrdinalIgnoreCase))
                return true;
            return name.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("UnityStubs", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Waylith", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("RimWorld", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("System", StringComparison.OrdinalIgnoreCase);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool IsStrictVanillaCallStack()
        {
            StackFrame[] frames = new StackTrace(2, false).GetFrames();
            if (frames == null || frames.Length == 0) return false;
            for (int i = 0; i < frames.Length; i++)
            {
                MethodBase method = frames[i].GetMethod();
                Type declaring = method?.DeclaringType;
                if (declaring == null) continue;
                Assembly asm = declaring.Assembly;
                if (asm == selfAssembly || asm == harmonyAssembly) continue;
                if (NativeRuntime.OwnsPublication(declaring.Module)) continue;
                if (!IsVanillaRenderAssembly(asm)) return false;
            }
            return true;
        }

        private static bool BlocksDetachedProjection()
        {
            if (!RenderDefenseScope.HasUntrustedHost || RenderDefenseScope.IsSuppressed) return false;
            Pawn pawn = RenderDefenseScope.ProjectionOwner();
            if (pawn == null) return false;
            if (!IsHardSuppressedPawn(pawn) && ((!PawnLife.Dead(pawn) && !pawn.Destroyed)
                || RenderDefenseScope.IsAllowedCorpse(pawn) || RenderDefenseScope.IsAllowedPortrait(pawn))) return false;
            RenderDefenseRegistry.RecordBlockedOffscreenDraw();
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool AllowsEngine3DSubmission()
        {
            if (LibraryMod.OffscreenRenderDefenseActive && BlocksDetachedProjection()) return false;
            if (!RenderDefenseScope.HasActiveEngine3DGuard) return true;
            if (RenderDefenseScope.IsSuppressed)
            {
                RenderDefenseRegistry.RecordBlockedSuppressedHostDraw();
                return false;
            }
            if (LibraryMod.StrictRenderDefenseActive)
            {
                if (RenderDefenseScope.InStrictCustomThing && !RenderDefenseScope.InVanillaGraphic)
                {
                    RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                    return false;
                }
                if (RenderDefenseScope.InVanillaPipeline) return true;
                if ((RenderDefenseScope.HasUntrustedHost && !RenderDefenseScope.InVanillaGraphic)
                    || !IsStrictVanillaCallStack())
                {
                    RenderDefenseRegistry.RecordBlockedStrictNonVanillaDraw();
                    return false;
                }
                return true;
            }
            if (RenderDefenseScope.IsUntrustedEntityless3DHost)
            {
                RenderDefenseRegistry.RecordBlockedEntitylessDraw();
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool AllowsEngine2DSubmission()
        {
            if (LibraryMod.OffscreenRenderDefenseActive && BlocksDetachedProjection()) return false;
            if (!RenderDefenseScope.IsSuppressed) return true;
            RenderDefenseRegistry.RecordBlockedSuppressedHostDraw();
            return false;
        }

        internal static void OnPawnErased(Pawn pawn, Corpse corpse, Map map, CellRect footprint, CellRect corpseFootprint)
        {
            ProcessTemporaryDrawing(pawn, true, corpse);
            DirtyMapMesh(map, footprint);
            DirtyMapMesh(map, corpseFootprint);
            if (pawn != null) PortraitsCache.SetDirty(pawn);
            if (!LibraryMod.RenderDefenseActive) return;
            if (pawn != null)
            {
                RenderDefenseRegistry.SuppressThingInternal(pawn);
                SuppressUnspawnedHeldItems(pawn);
            }
            if (corpse != null) RenderDefenseRegistry.SuppressThingInternal(corpse);
            if (pawn != null) SuppressOwnedHosts(pawn, map);
        }

        internal static void OnThingSuppressed(Thing thing, Map map, CellRect footprint)
        {
            if (thing == null) return;
            ProcessTemporaryDrawing(thing, true);
            DirtyMapMesh(map, footprint);
            if (LibraryMod.RenderDefenseActive) RenderDefenseRegistry.SuppressThingInternal(thing);
        }

        private static void SuppressUnspawnedHeldItems(Pawn pawn)
        {
            List<ThingWithComps> equipment = pawn.equipment?.AllEquipmentListForReading;
            if (equipment != null)
            {
                for (int i = 0; i < equipment.Count; i++)
                {
                    ThingWithComps item = equipment[i];
                    if (item != null && !item.Spawned) RenderDefenseRegistry.SuppressThingInternal(item);
                }
            }
            List<Apparel> apparel = pawn.apparel?.WornApparel;
            if (apparel != null)
            {
                for (int i = 0; i < apparel.Count; i++)
                {
                    Apparel item = apparel[i];
                    if (item != null && !item.Spawned) RenderDefenseRegistry.SuppressThingInternal(item);
                }
            }
            Thing carried = pawn.carryTracker?.CarriedThing;
            if (carried != null && !carried.Spawned) RenderDefenseRegistry.SuppressThingInternal(carried);
        }

        private static void DirtyMapMesh(Map map, CellRect footprint)
        {
            if (map == null || map.Disposed || map.mapDrawer == null || footprint.IsEmpty) return;
            foreach (IntVec3 cell in footprint)
            {
                if (cell.InBounds(map))
                    map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Things);
            }
        }

        internal static bool ProcessTemporaryDrawing(Thing target, bool remove, Thing companion = null)
        {
            List<Map> maps = Find.Maps;
            if (maps == null || temporaryDrawables == null) return false;
            bool found = false;
            for (int m = 0; m < maps.Count; m++)
            {
                Map map = maps[m];
                if (map == null || map.Disposed || map.temporaryThingDrawer == null) continue;
                List<TemporaryThingDrawable> list = temporaryDrawables(map.temporaryThingDrawer);
                if (list == null) continue;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    Thing item = list[i]?.thing;
                    if (item == null || !ReferenceEquals(item, target) && !ReferenceEquals(item, companion)) continue;
                    if (!remove) return true;
                    list.RemoveAt(i);
                    found = true;
                }
            }
            return found;
        }

        private static void SuppressOwnedHosts(Pawn pawn, Map preferredMap)
        {
            if (preferredMap?.components != null)
                SuppressOwnedComponents(pawn, preferredMap.components);
            List<Map> maps = Find.Maps;
            if (maps != null)
            {
                for (int i = 0; i < maps.Count; i++)
                {
                    Map map = maps[i];
                    if (map == null || ReferenceEquals(map, preferredMap) || map.components == null) continue;
                    SuppressOwnedComponents(pawn, map.components);
                }
            }
            List<GameComponent> gameComponents = Current.Game?.components;
            if (gameComponents != null) SuppressOwnedComponents(pawn, gameComponents);
        }

        private static void SuppressOwnedComponents<T>(Pawn pawn, List<T> components) where T : class
        {
            for (int i = 0; i < components.Count; i++)
            {
                T component = components[i];
                if (component == null || IsTrustedHost(component)) continue;
                try
                {
                    if (ReferenceEquals(ErasureOwnership.Resolve(component), pawn))
                        RenderDefenseRegistry.SuppressHostInternal(component, violator: false);
                }
                catch (Exception) { }
            }
        }

        private static void DenyPawn(Pawn pawn, bool countAsBlocked)
        {
            NotifyHostViolation(pawn);
            if (countAsBlocked) RenderDefenseRegistry.RecordBlockedPawnDraw();
        }

        private static void DenyCorpse(Corpse corpse)
        {
            NotifyHostViolation(corpse);
            RenderDefenseRegistry.RecordBlockedCorpseDraw();
        }

        private static void DenyThing(Thing thing, bool countAsBlocked)
        {
            NotifyHostViolation(thing);
            if (countAsBlocked) RenderDefenseRegistry.RecordBlockedThingDraw();
        }

        private static void NotifyHostViolation(Thing target)
        {
            object host = RenderDefenseScope.ActiveHost;
            if (host == null) return;
            RenderDefenseScope.EscalateCurrentHost();
            RenderDefenseRegistry.SuppressHostInternal(host, violator: true);
        }
    }
}
