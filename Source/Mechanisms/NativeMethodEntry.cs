using System;
using System.Reflection;
using LihuatLib.Integrations;

namespace LihuatLib.Mechanisms
{
    internal sealed class NativeMethodEntry
    {
        private readonly MethodBase original;
        private readonly byte[] canonical;
        private bool registered;
        internal MethodBase Original => original;
        internal byte[] Canonical => canonical;
        internal bool IsRegistered => registered && NativeRuntime.Status(original).State != NativeIlState.Missing;
        internal bool Intact => registered && NativeRuntime.Status(original).Intact;
        internal void MarkBatchRegistered() => registered = true;
        internal void ClearBatchRegistered() => registered = false;

        internal NativeMethodEntry(MethodBase original)
        {
            NativeRuntime.Validate(original);
            this.original = original;
            canonical = NativeRuntime.SourceBody(original)?.GetILAsByteArray() ?? throw new InvalidOperationException("Missing metadata IL: " + original);
        }

        internal void Publish(MethodInfo replacement, SharedHarmonyEntry shared = null, HarmonyPublishedBody harmony = null)
        {
            if (registered && NativeRuntime.Status(original).State == NativeIlState.Missing) registered = false;
            bool first = !registered;
            if (first) { NativeRuntime.Register(original, canonical, canonical, replacement); registered = true; }
            try
            {
                if (shared == null) NativeRuntime.Publish(original, replacement);
                else NativeRuntime.PublishShared(original, replacement, shared, harmony);
            }
            catch { if (first) Rollback(); throw; }
        }

        internal void Rollback()
        {
            if (!registered) return;
            if (NativeRuntime.Status(original).State == NativeIlState.Missing) { registered = false; return; }
            if (!NativeRuntime.Remove(original)) throw new InvalidOperationException("Native IL rollback failed: " + original);
            registered = false;
        }
    }
}
