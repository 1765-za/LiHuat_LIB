using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using LihuatLib.Configuration;
using LihuatLib.Core;
using LihuatLib.StarBlood;
using RimWorld;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class TransformationSpawnGuard
    {
        private const int Window = 2;

        internal sealed class Product
        {
            internal Pawn Source;
            internal int Tick;
            internal bool Rejected;
            internal bool Arrived;
        }

        internal sealed class History
        {
            internal readonly ConditionalWeakTable<Thing, Product> Products = new();
            internal readonly List<(Pawn Source, Map Map, int Tick)> Blocked = new();
            internal readonly List<(Thing Body, Map Map, IntVec3 Cell, int Count)> Arrivals = new();
            private readonly List<System.WeakReference<Thing>> pending = new();
            private readonly List<System.WeakReference<Thing>> rejected = new();
            private int lastTick = -1;

            internal bool HasActiveProducts => pending.Count != 0 || rejected.Count != 0;

            internal void AddProduct(Thing thing, Product product)
            {
                if (Products.TryAdd(thing, product))
                {
                    pending.Add(new System.WeakReference<Thing>(thing));
                    anyActiveProducts = true;
                }
            }

            internal void MarkRejected(Thing thing, Product product)
            {
                if (product.Rejected) return;
                product.Rejected = true;
                rejected.Add(new System.WeakReference<Thing>(thing));
                anyActiveProducts = true;
            }

            internal void RemoveProduct(Thing thing)
            {
                if (!Products.Remove(thing)) return;
                PruneTracked(lastTick, pruneExpired: false);
                SyncGlobalHint(this);
            }

            internal void Advance(int tick)
            {
                if (lastTick == tick) return;
                if (tick < lastTick)
                {
                    Blocked.Clear();
                    Products.Clear();
                    pending.Clear();
                    rejected.Clear();
                }
                else
                {
                    foreach (var entry in Arrivals)
                        if (Products.TryGetValue(entry.Body, out var product) && !product.Rejected)
                            Products.Remove(entry.Body);
                    for (int i = Blocked.Count - 1; i >= 0; i--)
                        if (tick - Blocked[i].Tick > Window) Blocked.RemoveAt(i);
                    PruneTracked(tick, pruneExpired: true);
                }
                Arrivals.Clear();
                lastTick = tick;
                SyncGlobalHint(this);
            }

            private void PruneTracked(int tick, bool pruneExpired)
            {
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    if (!pending[i].TryGetTarget(out Thing thing)
                        || !Products.TryGetValue(thing, out Product product)
                        || product.Rejected)
                    {
                        pending.RemoveAt(i);
                        continue;
                    }
                    if (pruneExpired && (tick < product.Tick || tick - product.Tick > Window))
                    {
                        Products.Remove(thing);
                        pending.RemoveAt(i);
                    }
                }
                for (int i = rejected.Count - 1; i >= 0; i--)
                {
                    if (!rejected[i].TryGetTarget(out Thing thing)
                        || !Products.TryGetValue(thing, out Product product)
                        || !product.Rejected)
                        rejected.RemoveAt(i);
                }
            }
        }

        private static volatile bool anyActiveProducts = true;
        internal static void MarkAmbiguous() => anyActiveProducts = true;
        internal static void SyncGlobalHint(History history)
        {
            LihuatGame current = LihuatGame.Current;
            anyActiveProducts = current == null || !ReferenceEquals(current.Transformations, history) || history.HasActiveProducts;
        }

        public static long BlockedSpawns { get; private set; }
        public static long RolledBackSpawns { get; private set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool IsRejectedProduct(Thing thing) => anyActiveProducts && thing != null
            && LihuatGame.Current?.Transformations.Products.TryGetValue(thing, out var product) == true && product.Rejected;

        private static bool Ignored => !HighMechanismPolicy.Maintenance || Scribe.mode != LoadSaveMode.Inactive
            || OperationScope.Transferring || OperationScope.Rebirthing || DeveloperExecution.Active;

        private static bool Protected(Pawn pawn) => pawn != null && !pawn.Destroyed && !PawnLife.Dead(pawn)
            && PawnContinuity.Find(pawn)?.Subject.ContinuityEnabled == true && !OperationScope.Terminates(pawn);

        // MakeThing is the creation boundary. GeneratePawn may instead return a redressed world pawn.
        internal static Thing Made(ThingDef def, ThingDef stuff, Thing result)
        {
            if (result == null || Ignored || result is Projectile or Mote or Filth or Fire or Gas or Corpse
                || result is IThingHolder && result is not Pawn || def.pawnFlyer != null) return result;
            var game = LihuatGame.Current;
            if (game?.Subjects.HasSubjects != true) return result;
            Pawn source = game.Regeneration.ReplacementSource;
            if (!Protected(source) || result == source || result.Spawned || result.holdingOwner != null) return result;
            int now = Find.TickManager.TicksGame;
            var history = game.Transformations;
            history.Advance(now);
            history.AddProduct(result, new Product { Source = source, Tick = now });
            return result;
        }

        internal static void NoteBlockedRemoval(Pawn protectedPawn)
        {
            if (Ignored || !Protected(protectedPawn) || protectedPawn.MapHeld is not Map map) return;
            var history = LihuatGame.Current?.Transformations;
            if (history == null) return;
            int now = Find.TickManager.TicksGame;
            history.Advance(now);
            for (int i = history.Blocked.Count - 1; i >= 0; i--)
                if (history.Blocked[i].Source == protectedPawn) history.Blocked.RemoveAt(i);
            history.Blocked.Add((protectedPawn, map, now));

            for (int i = history.Arrivals.Count - 1; i >= 0; i--)
            {
                var entry = history.Arrivals[i];
                Thing body = entry.Body;
                if (entry.Map != map || !body.Spawned || body.Map != map || body.Destroyed
                    || body.Position != entry.Cell || body.stackCount != entry.Count
                    || body is Pawn pawn && Protected(pawn)
                    || !history.Products.TryGetValue(body, out var product)
                    || product.Rejected || product.Source != protectedPawn) continue;
                history.Arrivals.RemoveAt(i);
                history.MarkRejected(body, product);
                try
                {
                    using (new OperationScope(OperationKind.TerminalDeath, body))
                        body.DeSpawn(DestroyMode.Vanish);
                    if (!body.Spawned) RolledBackSpawns++;
                }
                finally
                {
                    if (body.Spawned) product.Rejected = false;
                }
            }
        }

        internal static bool AllowsSpawn(Thing thing, Map map, bool afterLoad)
        {
            if (!anyActiveProducts || thing == null || afterLoad) return true;
            var history = LihuatGame.Current?.Transformations;
            if (history == null || !history.HasActiveProducts) return true;
            int now = Find.TickManager?.TicksGame ?? 0;
            history.Advance(now);
            if (!history.HasActiveProducts || !history.Products.TryGetValue(thing, out var product)) return true;
            if (product.Rejected) return false;
            if (product.Arrived || Ignored || thing.Spawned || thing.holdingOwner != null || thing.Destroyed
                || now - product.Tick > Window || thing is Pawn pawn && Protected(pawn)) return true;
            foreach (var entry in history.Blocked)
            {
                if (entry.Source != product.Source || !Protected(entry.Source) || entry.Source.MapHeld != entry.Map
                    || map != null && entry.Map != map) continue;
                history.MarkRejected(thing, product);
                BlockedSpawns++;
                return false;
            }
            return true;
        }

        internal static bool AllowsWorldEntry(Pawn pawn) => AllowsSpawn(pawn, null, false);

        internal static Thing Spawned(Thing thing, IntVec3 cell, Map map, Rot4 rotation, WipeMode wipe,
            bool afterLoad, bool forbid, Thing result)
        {
            if (!anyActiveProducts || thing == null) return result;
            var history = LihuatGame.Current?.Transformations;
            if (history == null || !history.HasActiveProducts || !history.Products.TryGetValue(thing, out var product)
                || product.Rejected || !ReferenceEquals(result, thing) || !thing.Spawned || thing.Map != map) return result;
            int now = Find.TickManager.TicksGame;
            history.Advance(now);
            if (!afterLoad && !Ignored && !product.Arrived && now >= product.Tick && now - product.Tick <= Window
                && Protected(product.Source) && product.Source.MapHeld == map)
            {
                product.Arrived = true;
                history.Arrivals.Add((thing, map, thing.Position, thing.stackCount));
            }
            else history.RemoveProduct(thing);
            return result;
        }
    }
}
