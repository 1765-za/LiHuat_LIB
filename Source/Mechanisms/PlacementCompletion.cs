using System;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class PlacementCompletion
    {
        internal static bool Place(Thing thing, IntVec3 cell, Rot4 rotation, Map map, out Thing placed,
            Action<Thing, int> notifyPlaced)
        {
            ThingOwner owner = thing.holdingOwner;
            Thing stack = thing.stackCount <= thing.def.stackLimit ? thing : thing.SplitOff(thing.def.stackLimit);
            int count = stack.stackCount;
            Thing spawned = GenSpawn.Spawn(stack, cell, map, rotation);
            placed = spawned?.Spawned == true && spawned.Map == map ? spawned : null;
            if (placed != null)
            {
                notifyPlaced?.Invoke(placed, count);
                return stack == thing;
            }

            if (stack.Destroyed || stack.Spawned || stack.holdingOwner != null && stack.holdingOwner != owner) return false;
            if (stack != thing && thing.TryAbsorbStack(stack, respectStackLimit: false)) return false;
            if (owner != null && stack.holdingOwner == null) owner.TryAdd(stack, canMergeWithExistingStacks: false);
            return false;
        }
    }
}
