using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RegenerationRecordScribe
    {
        private sealed class Entry
        {
            internal RegenerationSource Source;
            internal int MethodId;
        }

        private static readonly Dictionary<Type, Entry> sources = new();
        private static readonly Dictionary<MethodInfo, int> installed = new();
        private static int nextMethodId = 1;

        internal static void Register(RegenerationSource source)
        {
            source = source.CanonicalRecord;
            Type type = source.RecordType;
            if (type == null || !typeof(IExposable).IsAssignableFrom(type) || sources.ContainsKey(type)) return;
            MethodInfo method = type.GetInterfaceMap(typeof(IExposable)).TargetMethods[0];
            if (installed.TryGetValue(method, out int existingId))
            {
                sources.Add(type, new Entry { Source = source, MethodId = existingId });
                return;
            }
            int methodId = nextMethodId++;
            sources.Add(type, new Entry { Source = source, MethodId = methodId });
            try
            {
                NativeIlGuards.RegisterTransform(method, "lihuat.lib.regeneration.record", 1510, body =>
                {
                    DynamicMethod wrapper = IndependentIl.New(method);
                    ILGenerator il = wrapper.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Call, body);
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, methodId);
                    il.Emit(OpCodes.Call, GeneratedIntegrity.Create(AccessTools.Method(typeof(RegenerationRecordScribe), nameof(Expose))));
                    il.Emit(OpCodes.Ret);
                    return wrapper;
                });
                installed.Add(method, methodId);
            }
            catch (Exception error)
            {
                sources.Remove(type);
                Log.Warning("[LihuatLib.Regeneration] Recovery lineage serialization was not installed for " + type + ": " + error.GetType().Name);
            }
        }

        internal static void CaptureLineage(Pawn pawn)
        {
            if (pawn == null || sources.Count == 0) return;
            Core.RegenerationFlow flow = LihuatGame.Current?.Regeneration;
            if (flow == null) return;
            Game game = Current.Game;
            if (game?.components != null)
                for (int i = 0; i < game.components.Count; i++) TryCapture(game.components[i], pawn, flow);
            World world = Find.World;
            if (world?.components != null)
                for (int i = 0; i < world.components.Count; i++) TryCapture(world.components[i], pawn, flow);
            List<Map> maps = Find.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    List<MapComponent> components = maps[m]?.components;
                    if (components == null) continue;
                    for (int i = 0; i < components.Count; i++) TryCapture(components[i], pawn, flow);
                }
            }
            if (pawn.AllComps != null)
                for (int i = 0; i < pawn.AllComps.Count; i++) TryCapture(pawn.AllComps[i], pawn, flow);
        }

        private static void TryCapture(object record, Pawn pawn, Core.RegenerationFlow flow)
        {
            if (record == null || !sources.TryGetValue(record.GetType(), out Entry entry)) return;
            if (ReferenceEquals(entry.Source.Resolve(record), pawn)) flow.BindRecord(record, pawn, initial: true);
        }

        private static void Expose(object record, int methodId)
        {
            LoadSaveMode mode = Scribe.mode;
            if (mode != LoadSaveMode.Saving && mode != LoadSaveMode.LoadingVars && mode != LoadSaveMode.ResolvingCrossRefs) return;
            if (!sources.TryGetValue(record.GetType(), out Entry entry) || entry.MethodId != methodId) return;
            Core.RegenerationFlow flow = LihuatGame.Current?.Regeneration;
            if (flow == null) return;
            Pawn resolved = entry.Source.Resolve(record);
            if (mode == LoadSaveMode.ResolvingCrossRefs)
            {
                if (resolved != null) flow.BindRecord(record, resolved, initial: true);
                return;
            }
            flow.ExposeRecord(record, resolved, entry.Source.Identity(record));
        }
    }
}
