using System;
using System.Collections.Generic;
using LihuatLib.StarBlood;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static class PawnComponentMutation
    {
        public static void Clear(List<ThingComp> list)
        { if (!PawnContinuity.BlocksComponentMutation(list)) list.Clear(); }

        public static bool Remove(List<ThingComp> list, ThingComp component) =>
            !PawnContinuity.BlocksComponentMutation(list) && list.Remove(component);

        public static void RemoveAt(List<ThingComp> list, int index)
        { if (!PawnContinuity.BlocksComponentMutation(list)) list.RemoveAt(index); }

        public static int RemoveAll(List<ThingComp> list, Predicate<ThingComp> predicate) =>
            PawnContinuity.BlocksComponentMutation(list) ? 0 : list.RemoveAll(predicate);

        public static void RemoveRange(List<ThingComp> list, int index, int count)
        { if (!PawnContinuity.BlocksComponentMutation(list)) list.RemoveRange(index, count); }

        public static void Replace(List<ThingComp> list, int index, ThingComp component)
        { if (!PawnContinuity.BlocksComponentMutation(list)) list[index] = component; }

        public static void CollectionClear(ICollection<ThingComp> list)
        { if (!PawnContinuity.BlocksComponentMutation(list)) list.Clear(); }

        public static bool CollectionRemove(ICollection<ThingComp> list, ThingComp component) =>
            !PawnContinuity.BlocksComponentMutation(list) && list.Remove(component);

        public static void ListRemoveAt(IList<ThingComp> list, int index)
        { if (!PawnContinuity.BlocksComponentMutation(list)) list.RemoveAt(index); }

        public static void ListReplace(IList<ThingComp> list, int index, ThingComp component)
        { if (!PawnContinuity.BlocksComponentMutation(list)) list[index] = component; }
    }
}
