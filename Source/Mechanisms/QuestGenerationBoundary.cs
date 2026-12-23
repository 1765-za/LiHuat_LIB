using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LihuatLib.Core;
using LihuatLib.Dispatching;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class QuestGenerationBoundary
    {
        private static readonly MethodInfo thingDoTick = AccessTools.Method(typeof(Thing), nameof(Thing.DoTick));
        private static readonly MethodInfo worldObjectDoTick = AccessTools.Method(typeof(WorldObject), nameof(WorldObject.DoTick));
        private static readonly MethodInfo entityTickLong = AccessTools.Method(typeof(Entity), nameof(Entity.TickLong));
        private static readonly MethodInfo tickContainedThing = AccessTools.Method(typeof(QuestGenerationBoundary), nameof(TickContainedThing));
        private static readonly MethodInfo tickLongSafe = AccessTools.Method(typeof(QuestGenerationBoundary), nameof(TickLongSafe));
        private static readonly AccessTools.FieldRef<Thing, List<IThingHolder>> thingHolders =
            AccessTools.FieldRefAccess<Thing, List<IThingHolder>>("tmpHolders");
        private static readonly AccessTools.FieldRef<WorldObject, List<IThingHolder>> worldObjectHolders =
            AccessTools.FieldRefAccess<WorldObject, List<IThingHolder>>("tmpHolders");

        internal static void Install()
        {
            var transform = new DispatchMethod(typeof(QuestGenerationBoundary), nameof(Rewrite))
                { priority = Priority.First, order = 100 };
            NativeDispatcher.Register(AccessTools.Method(typeof(QuestNode), nameof(QuestNode.Run)), transpiler: transform);
            NativeDispatcher.Register(AccessTools.Method(typeof(QuestGen), nameof(QuestGen.Generate)), transpiler: transform);
            var healthTick = new DispatchMethod(typeof(QuestGenerationBoundary), nameof(RewriteHealthTick))
                { priority = Priority.First, order = 100 };
            foreach (string name in new[] { "HealthTick", "HealthTickInterval" })
                NativeDispatcher.Register(AccessTools.DeclaredMethod(typeof(Pawn_HealthTracker), name), transpiler: healthTick);
            foreach (string name in new[] { nameof(Verse.AI.JobDriver.DriverTick), nameof(Verse.AI.JobDriver.DriverTickInterval) })
                NativeDispatcher.Register(AccessTools.DeclaredMethod(typeof(Verse.AI.JobDriver), name), transpiler: transform);
            foreach (MethodInfo step in new[]
            {
                AccessTools.Method(typeof(WorldComponentUtility), nameof(WorldComponentUtility.WorldComponentTick)),
                AccessTools.Method(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick)),
                AccessTools.Method(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentTick)),
                AccessTools.Method(typeof(Quest), nameof(Quest.QuestTick)),
                AccessTools.Method(typeof(Quest), nameof(Quest.Notify_SignalReceived)),
                AccessTools.Method(typeof(Quest), nameof(Quest.CleanupQuestParts)),
                AccessTools.Method(typeof(TickList), nameof(TickList.Tick))
            })
            {
                NativeDispatcher.Register(step, transpiler: transform);
                NativeIlGuards.RegisterTransform(step, typeof(QuestGenerationBoundary).FullName + ".Scope", NativeIlGuards.ScopeOrder,
                    body => PawnGenerationBoundary.WrapCancellationScope(step, body));
            }
            MethodInfo ownerTick = AccessTools.Method(typeof(ThingOwner), nameof(ThingOwner.DoTick), Type.EmptyTypes);
            NativeDispatcher.Register(ownerTick, transpiler: new DispatchMethod(typeof(QuestGenerationBoundary), nameof(RewriteOwnerTick))
                { priority = Priority.First, order = 100 });
            NativeIlGuards.RegisterTransform(thingDoTick, typeof(QuestGenerationBoundary).FullName + ".Holders", NativeIlGuards.ScopeOrder,
                body => WrapHolderCleanup(thingDoTick, body, AccessTools.Method(typeof(QuestGenerationBoundary), nameof(ClearThingHolders))));
            NativeIlGuards.RegisterTransform(worldObjectDoTick, typeof(QuestGenerationBoundary).FullName + ".Holders", NativeIlGuards.ScopeOrder,
                body => WrapHolderCleanup(worldObjectDoTick, body, AccessTools.Method(typeof(QuestGenerationBoundary), nameof(ClearWorldObjectHolders))));
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase __originalMethod)
        {
            List<CodeInstruction> code = instructions.ToList();
            bool node = __originalMethod.DeclaringType == typeof(QuestNode);
            bool tickList = __originalMethod.DeclaringType == typeof(TickList);
            bool step = __originalMethod.DeclaringType == typeof(WorldComponentUtility)
                || __originalMethod.DeclaringType == typeof(MapComponentUtility)
                || __originalMethod.DeclaringType == typeof(GameComponentUtility)
                || __originalMethod.DeclaringType == typeof(Quest)
                || __originalMethod.DeclaringType == typeof(Verse.AI.JobDriver)
                || tickList;
            foreach (CodeInstruction instruction in code)
            {
                if (tickList && (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
                    && Equals(instruction.operand, entityTickLong))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = tickLongSafe;
                    yield return instruction;
                    continue;
                }
                if (instruction.blocks.Any(block => block.blockType == ExceptionBlockType.BeginCatchBlock && block.catchType == typeof(Exception)))
                {
                    var entry = new CodeInstruction(OpCodes.Dup);
                    entry.blocks.AddRange(instruction.blocks); instruction.blocks.Clear();
                    entry.labels.AddRange(instruction.labels); instruction.labels.Clear();
                    Label ordinary = generator.DefineLabel();
                    instruction.labels.Add(ordinary);
                    yield return entry;
                    yield return new CodeInstruction(OpCodes.Isinst, typeof(RegenerationDeniedException));
                    yield return new CodeInstruction(OpCodes.Brfalse, ordinary);
                    yield return new CodeInstruction(OpCodes.Pop);
                    if (step)
                    {
                        CodeInstruction leave = code.Skip(code.IndexOf(instruction) + 1)
                            .First(line => line.opcode == OpCodes.Leave || line.opcode == OpCodes.Leave_S);
                        yield return new CodeInstruction(OpCodes.Leave, leave.operand);
                    }
                    else
                    {
                        // Cancellation must escape inner quest catches before a partial quest can be published.
                        if (node)
                        {
                            Label closed = generator.DefineLabel();
                            yield return new CodeInstruction(OpCodes.Volatile);
                            yield return new CodeInstruction(OpCodes.Ldsfld, AccessTools.Field(typeof(DeepProfiler), nameof(DeepProfiler.enabled)));
                            yield return new CodeInstruction(OpCodes.Brfalse, closed);
                            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(DeepProfiler), nameof(DeepProfiler.End)));
                            var resume = new CodeInstruction(OpCodes.Nop);
                            resume.labels.Add(closed);
                            yield return resume;
                        }
                        yield return new CodeInstruction(OpCodes.Rethrow);
                    }
                }
                yield return instruction;
            }
        }

        private static IEnumerable<CodeInstruction> RewriteHealthTick(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            bool afterTick = false;
            CodeInstruction previous = null;
            foreach (CodeInstruction line in instructions)
            {
                if (line.operand is MethodInfo method && method.DeclaringType == typeof(Hediff)
                    && method.Name is nameof(Hediff.PostTick) or nameof(Hediff.PostTickInterval))
                    afterTick = true;
                if (afterTick && line.blocks.Any(b => b.blockType == ExceptionBlockType.BeginCatchBlock && b.catchType == typeof(Exception)))
                {
                    afterTick = false;
                    // Follow the successful tick's exit, not the nested RemoveHediff error handler.
                    if (previous != null && (previous.opcode == OpCodes.Leave || previous.opcode == OpCodes.Leave_S))
                    {
                        var ordinary = generator.DefineLabel();
                        yield return new CodeInstruction(OpCodes.Dup).MoveLabelsFrom(line).MoveBlocksFrom(line);
                        yield return new CodeInstruction(OpCodes.Isinst, typeof(RegenerationDeniedException));
                        yield return new CodeInstruction(OpCodes.Brfalse, ordinary);
                        yield return new CodeInstruction(OpCodes.Pop);
                        yield return new CodeInstruction(OpCodes.Leave, previous.operand);
                        line.labels.Add(ordinary);
                    }
                }
                yield return line;
                previous = line;
            }
        }

        private static IEnumerable<CodeInstruction> RewriteOwnerTick(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
                    && Equals(instruction.operand, thingDoTick))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = tickContainedThing;
                    replaced++;
                }
                yield return instruction;
            }
            if (replaced != 1) throw new InvalidOperationException("ThingOwner.DoTick dispatch changed.");
        }

        private static void TickContainedThing(Thing thing)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { thing.DoTick(); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { thing.DoTick(); }
            catch (RegenerationDeniedException) { }
        }

        private static void TickLongSafe(Entity entity)
        {
            if (PawnGenerationBoundary.InCancellationScope)
            {
                try { entity.TickLong(); }
                catch (RegenerationDeniedException) { }
                return;
            }
            using var _ = new PawnGenerationBoundary.CancellationScope(true);
            try { entity.TickLong(); }
            catch (RegenerationDeniedException) { }
        }

        private static void ClearThingHolders(Thing thing)
        {
            List<IThingHolder> holders = thingHolders(thing);
            if (holders != null && holders.Count != 0) holders.Clear();
        }

        private static void ClearWorldObjectHolders(WorldObject worldObject)
        {
            List<IThingHolder> holders = worldObjectHolders(worldObject);
            if (holders != null && holders.Count != 0) holders.Clear();
        }

        private static DynamicMethod WrapHolderCleanup(MethodInfo original, MethodInfo continuation, MethodInfo cleanup)
        {
            DynamicMethod wrapper = IndependentIl.New(original);
            wrapper.InitLocals = true;
            ILGenerator il = wrapper.GetILGenerator();
            il.BeginExceptionBlock();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, continuation);
            il.BeginFaultBlock();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, GeneratedIntegrity.Create(cleanup));
            il.EndExceptionBlock();
            il.Emit(OpCodes.Ret);
            return wrapper;
        }
    }
}
