using System;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using RimWorld;
using Verse;

namespace LihuatLib.Patches
{
    [DispatchTarget(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame), new[] { typeof(string) })]
    [DispatchOrder(42150)]
    internal static class NuclearSaveProtectionPatch
    {
        [DispatchPriority(Priority.First)]
        static void Prefix(ref string fileName)
        {
            string original = fileName;
            if (!NuclearModeBoundary.TryProtectSaveFileName(original, out string protectedName)) return;
            fileName = protectedName;
            try
            {
                Log.Warning("[LihuatLib.Nuclear] Redirected save '" + original + "' -> '" + protectedName
                    + "' to prevent overwriting pre-Nuclear save data.");
                if (Current.ProgramState == ProgramState.Playing && UnityData.IsInMainThread)
                {
                    Messages.Message(
                        "Lihuat_NuclearSaveRedirected".Translate(original, protectedName),
                        MessageTypeDefOf.CautionInput,
                        historical: false);
                }
            }
            catch { }
        }
    }
}
