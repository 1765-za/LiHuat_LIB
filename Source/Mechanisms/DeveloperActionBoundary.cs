using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Core;
using LudeonTK;
using Verse;

namespace LihuatLib.Mechanisms
{
    internal static class DeveloperActionBoundary
    {
        private sealed record ToolAction(Action Click, Action<Pawn> PawnAction);
        private static readonly ConditionalWeakTable<DebugTool, ToolAction> tools = new();
        private static readonly ConditionalWeakTable<FloatMenuOption, Action> floatOptions = new();
        private static readonly ConditionalWeakTable<Dialog_DebugOptionLister, HashSet<Action>> debugOptions = new();
        private static readonly FieldInfo clickField = AccessTools.Field(typeof(DebugTool), "clickAction");
        private static readonly AccessTools.FieldRef<FloatMenu, List<FloatMenuOption>> floatChoices =
            AccessTools.FieldRefAccess<FloatMenu, List<FloatMenuOption>>("options");
        private static readonly AccessTools.FieldRef<Dialog_DebugOptionListLister, List<DebugMenuOption>> debugChoices =
            AccessTools.FieldRefAccess<Dialog_DebugOptionListLister, List<DebugMenuOption>>("options");
        private static readonly Func<IntVec3, Map, IEnumerable<Pawn>> pawnsAt =
            AccessTools.Method(typeof(DebugActionNode), "PawnsAt").CreateDelegate<Func<IntVec3, Map, IEnumerable<Pawn>>>();
        private static readonly Type runtimeMethodType = typeof(object).GetMethod(nameof(ToString)).GetType();

        internal static void Install()
        {
            Register(typeof(DebugActionNode), nameof(DebugActionNode.Enter), nameof(InvokeNode), nameof(NodeTool), 2);
            Register(typeof(DebugTool), nameof(DebugTool.DebugToolOnGUI), nameof(InvokeTool), field: clickField);
            Register(typeof(FloatMenuOption), nameof(FloatMenuOption.Chosen), nameof(InvokeFloatOption));
            Register(typeof(Dialog_DebugOptionLister), "DebugAction", nameof(InvokeDebugOption));
            Register(typeof(Dialog_DebugOptionLister), "DebugToolMap", null, nameof(OptionTool), 1);
            NativeIlGuards.Guard(AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add)),
                AccessTools.Method(typeof(DeveloperActionBoundary), nameof(TrackOptions)), 1);
        }

        private static void Register(Type type, string name, string invoke, string createTool = null, int toolSites = 0, FieldInfo field = null)
        {
            MethodInfo original = AccessTools.DeclaredMethod(type, name);
            NativeIlGuards.RegisterLayer(original, typeof(DeveloperActionBoundary).FullName, NativeIlGuards.BodyOrder,
                _ => Rewrite(original, invoke, createTool, toolSites, field));
        }

        private static DynamicMethod Rewrite(MethodInfo original, string invoke, string createTool, int toolSites, FieldInfo field)
        {
            MethodInfo actionInvoke = typeof(Action).GetMethod(nameof(Action.Invoke));
            ConstructorInfo toolConstructor = typeof(DebugTool).GetConstructor(new[] { typeof(string), typeof(Action), typeof(Action) });
            MethodInfo invokeGate = Gate(invoke);
            MethodInfo toolGate = Gate(createTool);
            bool fromField = field == null;
            int invokes = 0, constructors = 0;
            DynamicMethod body = IndependentIl.Clone(original, rewrite: (il, opcode, operand) =>
            {
                if (opcode == OpCodes.Ldfld) fromField = field == null || Equals(operand, field);
                if (invokeGate != null && fromField && opcode == OpCodes.Callvirt && Equals(operand, actionInvoke))
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, invokeGate);
                    invokes++;
                    return true;
                }
                if (toolGate != null && opcode == OpCodes.Newobj && Equals(operand, toolConstructor))
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, toolGate);
                    constructors++;
                    return true;
                }
                return false;
            });
            if (invokes != (invoke == null ? 0 : 1) || constructors != toolSites)
                throw new InvalidOperationException("Developer action IL changed: " + original);
            return body;
        }

        private static MethodInfo Gate(string name) => name == null ? null :
            GeneratedIntegrity.Create(AccessTools.DeclaredMethod(typeof(DeveloperActionBoundary), name));

        internal static bool VanillaCallback(Delegate callback)
        {
            if (callback == null || !callback.HasSingleTarget) return false;
            MethodInfo method = callback.Method;
            Type owner = method.DeclaringType;
            if (method.GetType() != runtimeMethodType || owner?.Assembly != typeof(DebugActionNode).Assembly) return false;
            if (method.IsDefined(typeof(DebugActionAttribute), false)) return true;
            if (!method.IsDefined(typeof(CompilerGeneratedAttribute), false) && !owner.IsDefined(typeof(CompilerGeneratedAttribute), false))
                return false;
            while (owner.DeclaringType != null) owner = owner.DeclaringType;
            return AccessTools.GetDeclaredMethods(owner).Any(candidate => candidate.IsDefined(typeof(DebugActionAttribute), false)
                || candidate.IsDefined(typeof(DebugActionYielderAttribute), false));
        }

        internal static bool ProtectCallback(Delegate callback)
        {
            if (!Configuration.HighMechanismPolicy.NativeProtection) return true;
            MethodInfo method = NativeIlGuards.Definition(callback.Method);
            if (!NativeIlGuards.Contains(method)) NativeIlGuards.RetainEntries(new[] { method });
            return NativeIlGuards.Intact(method);
        }

        private static void InvokeNode(Action action, DebugActionNode node)
        {
            if (node.ActiveNow && node.sourceAttribute?.IsAllowedInCurrentGameState != false)
                DeveloperExecution.Apply(action, null, null);
            else action();
        }

        private static DebugTool NodeTool(string label, Action action, Action onGui, DebugActionNode node)
        {
            var tool = new DebugTool(label, action, onGui);
            if (!Prefs.DevMode || !node.ActiveNow || node.sourceAttribute?.IsAllowedInCurrentGameState == false
                || !DeveloperExecution.PlayerInput()) return tool;
            if (node.actionType == DebugActionType.ToolMapForPawns)
            {
                if (VanillaCallback(node.pawnAction)) tools.Add(tool, new ToolAction(action, node.pawnAction));
            }
            else if (VanillaCallback(action)) tools.Add(tool, new ToolAction(action, null));
            return tool;
        }

        private static void InvokeTool(Action action, DebugTool tool)
        {
            if (!DeveloperExecution.Enabled || DebugTools.curTool != tool || !tools.TryGetValue(tool, out ToolAction prepared)
                || !ReferenceEquals(action, prepared.Click) || !DeveloperExecution.PlayerInput())
            {
                action();
                return;
            }
            if (prepared.PawnAction == null)
            {
                DeveloperExecution.Apply(action, null, null);
                return;
            }
            Map map = Find.CurrentMap;
            IntVec3 cell = UI.MouseCell();
            if (map == null || !cell.InBounds(map)) return;
            foreach (Pawn pawn in pawnsAt(cell, map).ToList())
                DeveloperExecution.Apply(null, prepared.PawnAction, pawn);
        }

        private static void TrackOptions(Window window)
        {
            if (!DeveloperExecution.Active) return;
            if (window?.GetType() == typeof(FloatMenu))
            {
                foreach (FloatMenuOption option in floatChoices((FloatMenu)window))
                    if (VanillaCallback(option.action)) floatOptions.TryAdd(option, option.action);
            }
            if (window?.GetType() == typeof(Dialog_DebugOptionListLister))
            {
                var list = (Dialog_DebugOptionListLister)window;
                debugOptions.TryAdd(list, new HashSet<Action>(debugChoices(list).Select(o => o.method).Where(VanillaCallback),
                    ReferenceEqualityComparer.Instance));
            }
        }

        internal static void CaptureTool(DebugTool previous)
        {
            DebugTool current = DebugTools.curTool;
            if (current == null || current == previous || !DeveloperExecution.Active) return;
            if (clickField.GetValue(current) is Action action && VanillaCallback(action))
                tools.TryAdd(current, new ToolAction(action, null));
        }

        private static void InvokeFloatOption(Action action, FloatMenuOption option)
        {
            if (floatOptions.TryGetValue(option, out Action expected) && ReferenceEquals(action, expected))
                DeveloperExecution.Apply(action, null, null);
            else action();
        }

        private static void InvokeDebugOption(Action action, Dialog_DebugOptionLister window)
        {
            if (debugOptions.TryGetValue(window, out var actions) && actions.Contains(action))
                DeveloperExecution.Apply(action, null, null);
            else action();
        }

        private static DebugTool OptionTool(string label, Action action, Action onGui, Dialog_DebugOptionLister window)
        {
            var tool = new DebugTool(label, action, onGui);
            if (debugOptions.TryGetValue(window, out var actions) && actions.Contains(action) && DeveloperExecution.PlayerInput())
                tools.Add(tool, new ToolAction(action, null));
            return tool;
        }
    }
}
