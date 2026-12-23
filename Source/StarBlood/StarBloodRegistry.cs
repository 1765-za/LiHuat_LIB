using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Verse;

namespace LihuatLib.StarBlood
{
    public static class StarBloodRegistry
    {
        // WeakReference<Pawn> + ReferenceEquals fast filter: immune to mutable thingIDNumber tampering and holds no strong references.
        private static int globalHintMode = StarBloodRoster.AmbiguousMode;
        private static readonly System.WeakReference<Pawn> globalSinglePawn = new(null);

        private static void SetGlobalHint(int mode, Pawn pawn)
        {
            Volatile.Write(ref globalHintMode, StarBloodRoster.AmbiguousMode);
            globalSinglePawn.SetTarget(pawn);
            Volatile.Write(ref globalHintMode, mode);
        }

        internal static void MarkAmbiguous() => SetGlobalHint(StarBloodRoster.AmbiguousMode, null);

        internal static void SyncHint(StarBloodRoster roster)
        {
            LihuatGame current = LihuatGame.Current;
            if (current == null || !ReferenceEquals(current.Subjects, roster))
            {
                SetGlobalHint(StarBloodRoster.AmbiguousMode, null);
                return;
            }
            int mode = roster.HintMode;
            SetGlobalHint(mode, mode == StarBloodRoster.SingleSubjectMode ? roster.SinglePawn : null);
        }

        internal static bool HasNoSubjects => Volatile.Read(ref globalHintMode) == StarBloodRoster.NoSubjectMode;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool CouldBeSubject(object target)
        {
            int mode = Volatile.Read(ref globalHintMode);
            if (mode == StarBloodRoster.NoSubjectMode) return false;
            if (mode == StarBloodRoster.SingleSubjectMode && target is Pawn pawn
                && globalSinglePawn.TryGetTarget(out Pawn single) && !ReferenceEquals(single, pawn))
                return false;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static StarBloodRules For(Pawn pawn)
        {
            if (pawn == null) return null;
            int mode = Volatile.Read(ref globalHintMode);
            if (mode == StarBloodRoster.NoSubjectMode) return null;
            if (mode == StarBloodRoster.SingleSubjectMode
                && globalSinglePawn.TryGetTarget(out Pawn single) && !ReferenceEquals(single, pawn))
                return null;
            return LihuatGame.Current is LihuatGame game ? game.Subjects.Find(pawn) : null;
        }

        internal static void Register(StarBloodRules engine) => LihuatGame.Current.Subjects.Register(engine);
        internal static void Remove(Pawn pawn, StarBloodRules engine)
        {
            if (For(pawn) == engine) LihuatGame.Current.Subjects.Remove(engine);
        }
    }
}
