using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Verse;

namespace LihuatLib.Mechanisms
{
    public static partial class PinnedHediffs
    {
        private sealed class Registry
        {
            internal readonly Game Game;
            internal readonly ConditionalWeakTable<Pawn, Owner> Owners = new();
            internal readonly ConditionalWeakTable<HediffSet, Owner> Sets = new();
            internal readonly ConditionalWeakTable<List<Hediff>, Owner> Lists = new();
            internal readonly ConditionalWeakTable<Hediff, Entry> Entries = new();
            internal readonly object SnapshotLock = new();
            internal System.WeakReference<Entry>[] Snapshot = Array.Empty<System.WeakReference<Entry>>();
            internal Registry(Game game) { Game = game; }
        }

        private sealed class RegistryStore
        {
            // Ephemeron ConditionalWeakTable keeps Game->Registry collectible immediately when Game exits.
            internal readonly ConditionalWeakTable<Game, Registry> ByGame = new();
            internal readonly object CreateLock = new();
            internal Registry NullGame;
        }
    }
}
