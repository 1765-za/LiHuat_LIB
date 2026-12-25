using System;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RenderDefenseScope
    {
        internal readonly struct EntityToken
        {
            internal readonly bool Entered;
            internal readonly Thing PreviousOuterThing;
            internal readonly bool PreviousOuterUntrusted;
            internal readonly Map PreviousRenderMap;
            internal readonly bool HasHostOverride;
            internal readonly HostToken HostBackup;
            internal readonly bool EnteredStrictCustomThing;
            internal readonly bool EnteredVanillaGraphic;

            internal EntityToken(bool entered, Thing previousOuterThing, bool previousOuterUntrusted,
                Map previousRenderMap, bool hasHostOverride, HostToken hostBackup,
                bool enteredStrictCustomThing = false, bool enteredVanillaGraphic = false)
            {
                Entered = entered;
                PreviousOuterThing = previousOuterThing;
                PreviousOuterUntrusted = previousOuterUntrusted;
                PreviousRenderMap = previousRenderMap;
                HasHostOverride = hasHostOverride;
                HostBackup = hostBackup;
                EnteredStrictCustomThing = enteredStrictCustomThing;
                EnteredVanillaGraphic = enteredVanillaGraphic;
            }
        }

        internal readonly struct CorpseToken
        {
            internal readonly bool Entered;
            internal readonly Pawn PreviousCorpse;
            internal readonly Thing PreviousOuterThing;
            internal readonly bool PreviousOuterUntrusted;
            internal readonly Map PreviousRenderMap;

            internal CorpseToken(bool entered, Pawn previousCorpse, Thing previousOuterThing,
                bool previousOuterUntrusted, Map previousRenderMap)
            {
                Entered = entered;
                PreviousCorpse = previousCorpse;
                PreviousOuterThing = previousOuterThing;
                PreviousOuterUntrusted = previousOuterUntrusted;
                PreviousRenderMap = previousRenderMap;
            }
        }

        internal readonly struct PortraitToken
        {
            internal readonly bool Entered;
            internal readonly Pawn PreviousPortrait;
            internal PortraitToken(bool entered, Pawn previousPortrait)
            {
                Entered = entered;
                PreviousPortrait = previousPortrait;
            }
        }

        internal readonly struct MapToken
        {
            internal readonly bool Entered;
            internal readonly Map PreviousMap;
            internal MapToken(bool entered, Map previousMap)
            {
                Entered = entered;
                PreviousMap = previousMap;
            }
        }

        internal readonly struct GuiToken
        {
            internal readonly bool Entered;
            internal GuiToken(bool entered) => Entered = entered;
        }

        internal readonly struct TrustedCompToken
        {
            internal readonly bool Entered;
            internal TrustedCompToken(bool entered) => Entered = entered;
        }

        internal readonly struct PipelineToken
        {
            internal readonly bool Entered;
            internal PipelineToken(bool entered) => Entered = entered;
        }

        internal readonly struct HostToken
        {
            internal readonly bool Entered;
            internal readonly object PreviousHost;
            internal readonly bool PreviousIsMap3D;
            internal readonly bool PreviousEscalated;
            internal readonly int PreviousSuppressDepth;
            internal readonly int PreviousEntityDepth;

            internal HostToken(bool entered, object previousHost, bool previousIsMap3D, bool previousEscalated,
                int previousSuppressDepth, int previousEntityDepth)
            {
                Entered = entered;
                PreviousHost = previousHost;
                PreviousIsMap3D = previousIsMap3D;
                PreviousEscalated = previousEscalated;
                PreviousSuppressDepth = previousSuppressDepth;
                PreviousEntityDepth = previousEntityDepth;
            }
        }

        [ThreadStatic] private static int entityDrawDepth;
        [ThreadStatic] private static int suppressDepth;
        [ThreadStatic] private static int trustedCompDepth;
        [ThreadStatic] private static int unityOnGuiDepth;
        [ThreadStatic] private static int vanillaPipelineDepth;
        [ThreadStatic] private static int strictCustomThingDepth;
        [ThreadStatic] private static int vanillaGraphicDepth;
        [ThreadStatic] private static Pawn activeCorpsePawn;
        [ThreadStatic] private static Pawn activePortraitPawn;
        [ThreadStatic] private static Map activeRenderMap;
        [ThreadStatic] private static Thing activeOuterThing;
        [ThreadStatic] private static bool activeOuterThingUntrusted;
        [ThreadStatic] private static object activeHost;
        [ThreadStatic] private static Pawn projectionOwner;
        [ThreadStatic] private static bool projectionOwnerResolved;
        [ThreadStatic] private static bool activeHostIsMap3D;
        [ThreadStatic] private static bool activeHostEscalated;

        internal static bool IsSuppressed
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => suppressDepth > 0;
        }

        internal static bool HasUntrustedHost
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => activeHost != null;
        }

        internal static bool IsInUntrustedMap3DHost
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => activeHost != null && activeHostIsMap3D;
        }

        internal static bool IsUntrustedEntityless3DHost
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => activeHost != null && entityDrawDepth == 0;
        }

        internal static bool HasActiveEngine3DGuard
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => LibraryMod.StrictRenderDefenseActive || suppressDepth > 0 || (activeHost != null && entityDrawDepth == 0);
        }

        internal static bool InVanillaPipeline
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => vanillaPipelineDepth > 0;
        }

        internal static bool InStrictCustomThing
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => strictCustomThingDepth > 0;
        }

        internal static bool InVanillaGraphic
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => vanillaGraphicDepth > 0;
        }

        internal static object ActiveHost
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => activeHost;
        }

        internal static Pawn ProjectionOwner()
        {
            if (activeHost == null) return null;
            if (!projectionOwnerResolved)
            {
                projectionOwnerResolved = true;
                projectionOwner = ErasureOwnership.Resolve(activeHost);
            }
            return projectionOwner;
        }

        internal static Map ActiveRenderMap
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => activeRenderMap;
        }

        internal static Thing ActiveOuterThing
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => activeOuterThing;
        }

        internal static bool IsInUntrustedOuterThing
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => activeOuterThing != null && activeOuterThingUntrusted;
        }

        internal static bool IsInTrustedThingComp
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => trustedCompDepth > 0;
        }

        internal static bool InUnityOnGui
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => unityOnGuiDepth > 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsAllowedCorpse(Pawn pawn) => pawn != null && ReferenceEquals(activeCorpsePawn, pawn);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsAllowedPortrait(Pawn pawn) => pawn != null && ReferenceEquals(activePortraitPawn, pawn);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static EntityToken EnterEntity(Thing owner = null, bool ownerUntrusted = false, bool ownerAlreadySuppressed = false,
            bool strictCustomThing = false, bool vanillaGraphic = false)
        {
            Thing prevOuter = activeOuterThing;
            bool prevOuterUntrusted = activeOuterThingUntrusted;
            Map prevMap = activeRenderMap;
            entityDrawDepth++;
            if (strictCustomThing) strictCustomThingDepth++;
            if (vanillaGraphic) vanillaGraphicDepth++;

            bool hasHostOverride = false;
            HostToken hostBackup = default;

            if (owner != null && activeOuterThing == null)
            {
                activeOuterThing = owner;
                activeOuterThingUntrusted = ownerUntrusted;
                if (activeRenderMap == null)
                {
                    Map ownerMap = owner.MapHeld;
                    if (ownerMap != null) activeRenderMap = ownerMap;
                }
                if (ownerUntrusted)
                {
                    hasHostOverride = true;
                    hostBackup = EnterHost(owner, isMap3D: true, alreadySuppressed: ownerAlreadySuppressed, preserveEntityDepth: true);
                }
            }
            return new EntityToken(true, prevOuter, prevOuterUntrusted, prevMap, hasHostOverride, hostBackup,
                strictCustomThing, vanillaGraphic);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitEntity(EntityToken token)
        {
            if (!token.Entered) return;
            if (token.HasHostOverride) ExitHost(token.HostBackup);
            if (token.EnteredVanillaGraphic && vanillaGraphicDepth > 0) vanillaGraphicDepth--;
            if (token.EnteredStrictCustomThing && strictCustomThingDepth > 0) strictCustomThingDepth--;
            activeOuterThing = token.PreviousOuterThing;
            activeOuterThingUntrusted = token.PreviousOuterUntrusted;
            activeRenderMap = token.PreviousRenderMap;
            if (entityDrawDepth > 0) entityDrawDepth--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static CorpseToken EnterCorpse(Corpse corpse, Pawn inner)
        {
            Pawn previous = activeCorpsePawn;
            Thing prevOuter = activeOuterThing;
            bool prevOuterUntrusted = activeOuterThingUntrusted;
            Map prevMap = activeRenderMap;
            activeCorpsePawn = inner;
            if (corpse != null && activeOuterThing == null)
            {
                activeOuterThing = corpse;
                activeOuterThingUntrusted = false;
            }
            if (activeRenderMap == null && corpse != null)
            {
                Map corpseMap = corpse.MapHeld;
                if (corpseMap != null) activeRenderMap = corpseMap;
            }
            entityDrawDepth++;
            return new CorpseToken(true, previous, prevOuter, prevOuterUntrusted, prevMap);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitCorpse(CorpseToken token)
        {
            if (!token.Entered) return;
            activeCorpsePawn = token.PreviousCorpse;
            activeOuterThing = token.PreviousOuterThing;
            activeOuterThingUntrusted = token.PreviousOuterUntrusted;
            activeRenderMap = token.PreviousRenderMap;
            if (entityDrawDepth > 0) entityDrawDepth--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static PortraitToken EnterPortrait(Pawn pawn)
        {
            Pawn previous = activePortraitPawn;
            activePortraitPawn = pawn;
            entityDrawDepth++;
            return new PortraitToken(true, previous);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitPortrait(PortraitToken token)
        {
            if (!token.Entered) return;
            activePortraitPawn = token.PreviousPortrait;
            if (entityDrawDepth > 0) entityDrawDepth--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static MapToken EnterRenderMap(Map map)
        {
            if (map == null) return default;
            Map previous = activeRenderMap;
            activeRenderMap = map;
            return new MapToken(true, previous);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitRenderMap(MapToken token)
        {
            if (!token.Entered) return;
            activeRenderMap = token.PreviousMap;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static GuiToken EnterUnityOnGui()
        {
            unityOnGuiDepth++;
            return new GuiToken(true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitUnityOnGui(GuiToken token)
        {
            if (token.Entered && unityOnGuiDepth > 0) unityOnGuiDepth--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static TrustedCompToken EnterTrustedComp()
        {
            trustedCompDepth++;
            return new TrustedCompToken(true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitTrustedComp(TrustedCompToken token)
        {
            if (token.Entered && trustedCompDepth > 0) trustedCompDepth--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static PipelineToken EnterVanillaPipeline()
        {
            vanillaPipelineDepth++;
            return new PipelineToken(true);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitVanillaPipeline(PipelineToken token)
        {
            if (token.Entered && vanillaPipelineDepth > 0) vanillaPipelineDepth--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static HostToken EnterHost(object host, bool isMap3D, bool alreadySuppressed, bool preserveEntityDepth = false)
        {
            var token = new HostToken(true, activeHost, activeHostIsMap3D, activeHostEscalated, suppressDepth, entityDrawDepth);
            activeHost = host;
            projectionOwner = null;
            projectionOwnerResolved = false;
            activeHostIsMap3D = isMap3D;
            activeHostEscalated = alreadySuppressed;
            if (!preserveEntityDepth) entityDrawDepth = 0;
            if (alreadySuppressed) suppressDepth = token.PreviousSuppressDepth + 1;
            return token;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EscalateCurrentHost()
        {
            if (activeHost == null || activeHostEscalated) return;
            activeHostEscalated = true;
            suppressDepth++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ExitHost(HostToken token)
        {
            if (!token.Entered) return;
            activeHost = token.PreviousHost;
            projectionOwner = null;
            projectionOwnerResolved = false;
            activeHostIsMap3D = token.PreviousIsMap3D;
            activeHostEscalated = token.PreviousEscalated;
            suppressDepth = token.PreviousSuppressDepth;
            entityDrawDepth = token.PreviousEntityDepth;
        }
    }
}
