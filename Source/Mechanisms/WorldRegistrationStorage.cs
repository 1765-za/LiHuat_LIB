using System.Collections.Generic;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class WorldRegistrationStorage
    {
        private static readonly AccessTools.FieldRef<WorldPawns, HashSet<Pawn>> alive = AccessTools.FieldRefAccess<WorldPawns, HashSet<Pawn>>("pawnsAlive");
        private static readonly AccessTools.FieldRef<WorldPawns, HashSet<Pawn>> mothballed = AccessTools.FieldRefAccess<WorldPawns, HashSet<Pawn>>("pawnsMothballed");
        private static readonly AccessTools.FieldRef<WorldPawns, HashSet<Pawn>> dead = AccessTools.FieldRefAccess<WorldPawns, HashSet<Pawn>>("pawnsDead");
        private static readonly AccessTools.FieldRef<WorldPawns, HashSet<Pawn>> kept = AccessTools.FieldRefAccess<WorldPawns, HashSet<Pawn>>("pawnsForcefullyKeptAsWorldPawns");

        internal readonly struct Snapshot
        {
            internal readonly WorldPawns World;
            internal readonly Pawn Pawn;
            internal readonly bool Present, Mothballed, Kept;
            internal readonly int ArrivalTick;

            internal Snapshot(WorldPawns world, Pawn pawn)
            {
                World = world;
                Pawn = pawn;
                Present = Process(world, pawn, false);
                Mothballed = ReferenceSetStorage<Pawn>.Contains(mothballed(world), pawn);
                Kept = ReferenceSetStorage<Pawn>.Contains(kept(world), pawn);
                ArrivalTick = pawn.becameWorldPawnTickAbs;
            }
        }

        internal static bool Process(WorldPawns world, Pawn pawn, bool remove) => world != null
            && (RegistrationStorage.Set(alive(world), pawn, remove) | RegistrationStorage.Set(mothballed(world), pawn, remove)
                | RegistrationStorage.Set(dead(world), pawn, remove) | RegistrationStorage.Set(kept(world), pawn, remove));

        internal static bool HasResidue(WorldPawns world, Pawn pawn) => world != null && pawn != null
            && (ContainsReference(alive(world), pawn) || ContainsReference(mothballed(world), pawn)
                || ContainsReference(dead(world), pawn) || ContainsReference(kept(world), pawn));

        private static bool ContainsReference(HashSet<Pawn> set, Pawn pawn)
            => set != null && set.TryGetValue(pawn, out Pawn actual) && ReferenceEquals(actual, pawn);

        internal static bool OwnsSet(WorldPawns world, HashSet<Pawn> candidate) => world != null && candidate != null
            && (ReferenceEquals(alive(world), candidate) || ReferenceEquals(mothballed(world), candidate)
                || ReferenceEquals(dead(world), candidate) || ReferenceEquals(kept(world), candidate));

        internal static void Restore(Snapshot snapshot, bool isDead)
        {
            HashSet<Pawn> destination = isDead ? dead(snapshot.World)
                : snapshot.Mothballed ? mothballed(snapshot.World) : alive(snapshot.World);
            destination.Add(snapshot.Pawn);
            if (snapshot.Kept) kept(snapshot.World).Add(snapshot.Pawn);
            snapshot.Pawn.becameWorldPawnTickAbs = snapshot.ArrivalTick;
        }
    }
}
