using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Configuration;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class RegenerationFactoryGuard
    {
        private static readonly MethodInfo factory = AccessTools.Method(typeof(PawnGenerator), nameof(PawnGenerator.GeneratePawn),
            new[] { typeof(PawnKindDef), typeof(Faction), typeof(PlanetTile?) });
        private static readonly MethodInfo generate = AccessTools.Method(typeof(RegenerationFactoryGuard), nameof(Generate));
        private static readonly List<string> installFailures = new();
        internal static int InstallFailureCount { get; private set; }
        internal static IReadOnlyList<string> InstallFailures => installFailures;

        private static void RecordInstallFailure(MethodInfo method, Exception error)
        {
            InstallFailureCount++;
            string reason = (error?.GetType().Name ?? "Error") + ": " + (error?.Message ?? "");
            string detail = "RegenerationFactoryGuard: " + (method?.DeclaringType?.FullName ?? "<method>") + "." + (method?.Name ?? "?")
                + " (" + reason + ")";
            if (installFailures.Count < 32) installFailures.Add(detail);
            LibraryPreparation.RecordInstallFailure("RegenerationFactoryGuard", method, reason);
            Log.Warning("[LihuatLib.Regeneration] Replacement generation was not guarded for " + method + ": " + (error?.Message ?? error?.GetType().Name));
        }

        internal static void Discover()
        {
            if (!HighMechanismPolicy.Scanning) return;
            var reader = new LifeIlReader();
            var transform = new DispatchMethod(typeof(RegenerationFactoryGuard), nameof(Rewrite))
                { priority = Priority.Last, order = 150 };
            foreach (MethodInfo method in LifeCallGraph.Callers(factory).Select(edge => edge.Caller).Distinct())
            {
                if (!LifeResourceEvidence.IsCustom(method.DeclaringType) || method.ContainsGenericParameters
                    || method.DeclaringType.IsValueType || PatchProvenance.IsReplacement(method)) continue;
                bool proven;
                try
                {
                    List<CodeInstruction> code = reader.Read(method);
                    if (!RegenerationFactorySites.Find(code, factory).Any()) continue;
                    RegenerationEvidence evidence = new RegenerationAnalysis(reader).Inspect(method);
                    proven = RegenerationAnalysis.Proven(evidence, false);
                }
                catch (Exception error) when (LifeDiscoveryMetadata.ResolutionFailure(error))
                {
                    LifeDiscoveryMetadata.Report(method, error);
                    continue;
                }
                catch (Exception error)
                {
                    RecordInstallFailure(method, error);
                    continue;
                }
                if (!proven) continue;
                try
                {
                    Action recovered = LibraryPreparation.BeginInstallRetry(nameof(RegenerationFactoryGuard), method);
                    NativeDispatcher.Register(method, transpiler: transform);
                    if (NativeIlGuards.InInstallScope)
                        NativeIlGuards.OnDeferredFailure(method, error => RecordInstallFailure(method, error));
                    NativeIlGuards.OnScopeCommitted(recovered);
                }
                catch (Exception error)
                {
                    RecordInstallFailure(method, error);
                }
            }
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            List<CodeInstruction> code = instructions.ToList();
            var sources = new Dictionary<int, LocalBuilder>();
            var calls = new Dictionary<int, LocalBuilder>();
            foreach (var site in RegenerationFactorySites.Find(code, factory))
            {
                if (!sources.TryGetValue(site.KindRead, out LocalBuilder source))
                    sources.Add(site.KindRead, source = generator.DeclareLocal(typeof(Pawn)));
                calls.Add(site.Call, source);
            }
            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction line = code[i];
                if (sources.TryGetValue(i, out LocalBuilder source))
                {
                    var capture = new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(line).MoveBlocksFrom(line);
                    yield return capture;
                    yield return new CodeInstruction(OpCodes.Stloc, source);
                }
                if (calls.TryGetValue(i, out source))
                {
                    yield return new CodeInstruction(OpCodes.Ldloc, source).MoveLabelsFrom(line).MoveBlocksFrom(line);
                    line.operand = generate;
                }
                yield return line;
            }
        }

        private static Pawn Generate(PawnKindDef kind, Faction faction, PlanetTile? tile, Pawn source)
        {
            RegenerationFlow flow = LihuatGame.Current?.Regeneration;
            RegenerationFlow.Scope scope = default;
            if (flow != null && !flow.Begin(source, RegenerationKind.Replacement, out scope))
            {
                PawnGenerationBoundary.ThrowIfCancelling();
                return null;
            }
            using (scope)
            {
                try { return PawnGenerator.GeneratePawn(kind, faction, tile); }
                catch (RegenerationDeniedException)
                {
                    if (PawnGenerationBoundary.InCancellationScope) throw;
                    return null;
                }
            }
        }
    }
}
