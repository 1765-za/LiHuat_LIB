using System.Runtime.CompilerServices;
using LihuatLib.Dispatching;
using RimWorld;
using Verse.Sound;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(Tornado), "Tick")]
    [DispatchOrder(427)]
    internal static class TornadoSoundPatch
    {
        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CreateSustainer")]
        private static extern void CreateSustainer(Tornado storm);

        static void Prefix(Tornado __instance, Sustainer ___sustainer)
        {
            if (___sustainer is { Ended: true } && __instance.Spawned)
                CreateSustainer(__instance);
        }
    }
}