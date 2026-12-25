using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LihuatLib.Mechanisms;

namespace LihuatLib.Dispatching
{
    public static class NativeDispatcher
    {
        private sealed class Entry
        {
            internal readonly MethodBase Target;
            internal List<DispatchHandler> Handlers = new();
            internal GenericDispatchEntry Generic;
            internal Entry(MethodBase target) { Target = target; }
            internal DynamicMethod Build(MethodInfo body) => DispatchCompiler.Build(Target, body, Handlers);
        }
        private static readonly Dictionary<MethodBase, Entry> entries = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<MethodBase, int> registeredTranspilerCounts = new();
        private const string LayerId = "LihuatLib.Dispatching.Gameplay";
        private const int LayerOrder = 500;
        public static int Count => entries.Count;
        public static int HandlerCount => entries.Values.Sum(e => e.Handlers.Count);
        internal static int GenericCount => entries.Values.Count(e => e.Generic != null);
        internal static MethodInfo GenericControl(MethodBase target) => target is MethodInfo info
            && entries.TryGetValue(GenericMethodIdentity.Definition(info), out Entry entry) ? entry.Generic?.Control : null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void InstallAssembly(Assembly assembly)
        {
            bool callerIsInfrastructure = CodePublicationAuthority.RequireDispatchCaller();
            if (assembly == null) throw new ArgumentNullException(nameof(assembly));
            bool isolate = NativeIlGuards.CurrentScopeIsolated;
            Type[] allTypes;
            try { allTypes = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException error)
            {
                if (!isolate) throw;
                NativeIlGuards.NotifyAmbientFailure(null, new InvalidOperationException(
                    "Partial type load while scanning dispatch assembly " + assembly.GetName().Name + ": " + error.Message, error));
                allTypes = error.Types?.Where(t => t != null).ToArray() ?? Array.Empty<Type>();
            }
            var adapters = new List<Type>();
            for (int i = 0; i < allTypes.Length; i++)
            {
                Type type = allTypes[i];
                if (type == null) continue;
                try
                {
                    if (type.IsDefined(typeof(DispatchTargetAttribute))) adapters.Add(type);
                }
                catch (Exception error) when (isolate)
                {
                    NativeIlGuards.NotifyAmbientFailure(null, new InvalidOperationException(
                        "Dispatch attribute read failed for " + type.FullName + ": " + error.Message, error));
                }
            }
            InstallTypes(adapters.ToArray(), callerIsInfrastructure);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Install(params Type[] adapters)
        {
            bool callerIsInfrastructure = CodePublicationAuthority.RequireDispatchCaller();
            InstallTypes(adapters, callerIsInfrastructure);
        }

        private static void InstallTypes(Type[] types, bool callerIsInfrastructure)
        {
            using (var scope = NativeIlGuards.JoinOrOpenInstallScope())
            {
                bool isolate = NativeIlGuards.CurrentScopeIsolated;
                var grouped = new Dictionary<MethodBase, List<DispatchHandler>>();
                var targetOrder = new List<MethodBase>();
                if (types != null)
                {
                    for (int i = 0; i < types.Length; i++)
                    {
                        Type type = types[i];
                        if (type == null) continue;
                        if (!isolate)
                        {
                            CollectMetadata(type, grouped, targetOrder);
                            continue;
                        }
                        try { CollectMetadata(type, grouped, targetOrder); }
                        catch (Exception error)
                        {
                            NativeIlGuards.NotifyAmbientFailure(null, new InvalidOperationException(
                                "Dispatch metadata read failed for " + type.FullName + ": " + error.Message, error));
                        }
                    }
                }
                for (int i = 0; i < targetOrder.Count; i++)
                {
                    MethodBase target = targetOrder[i];
                    DispatchHandler[] handlers = grouped[target].ToArray();
                    if (!isolate)
                    {
                        Add(target, handlers, callerIsInfrastructure);
                        continue;
                    }
                    try { Add(target, handlers, callerIsInfrastructure); }
                    catch (Exception error)
                    {
                        NativeIlGuards.NotifyAmbientFailure(target, error);
                    }
                }
                scope.Commit();
            }
        }

        private static void CollectMetadata(Type type, Dictionary<MethodBase, List<DispatchHandler>> grouped, List<MethodBase> targetOrder)
        {
            var buffered = new List<(MethodBase Target, DispatchHandler Handler)>();
            foreach (var item in DispatchMetadata.Read(type)) buffered.Add(item);
            for (int i = 0; i < buffered.Count; i++)
            {
                var item = buffered[i];
                if (!grouped.TryGetValue(item.Target, out List<DispatchHandler> list))
                {
                    list = new List<DispatchHandler>();
                    grouped.Add(item.Target, list);
                    targetOrder.Add(item.Target);
                }
                list.Add(item.Handler);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Register(MethodBase target, DispatchMethod prefix = null, DispatchMethod postfix = null,
            DispatchMethod transpiler = null, DispatchMethod finalizer = null)
        {
            bool callerIsInfrastructure = CodePublicationAuthority.RequireDispatchCaller();
            var handlers = new List<DispatchHandler>();
            Collect(prefix, DispatchPhase.Prefix); Collect(postfix, DispatchPhase.Postfix);
            Collect(transpiler, DispatchPhase.Transpiler); Collect(finalizer, DispatchPhase.Finalizer);
            Add(target ?? throw new ArgumentNullException(nameof(target)), handlers, callerIsInfrastructure);
            void Collect(DispatchMethod callback, DispatchPhase phase)
            {
                if (callback != null) handlers.Add(new DispatchHandler { Method = callback.Method, Phase = phase,
                    Priority = callback.priority, Order = callback.order });
            }
        }

        private static void Add(MethodBase target, IEnumerable<DispatchHandler> added, bool callerIsInfrastructure)
        {
            Core.LibraryCapabilities.RequirePublicationThread();
            if (target is MethodInfo info) target = NativeIlGuards.Definition(info);
            if (!callerIsInfrastructure && CodePublicationAuthority.IsProtectedTarget(target))
                throw new UnauthorizedAccessException("Library consumers cannot dispatch onto protected infrastructure methods: " + target);
            if (NuclearModeBoundary.IsNeutralized(target?.DeclaringType?.Assembly))
                return;
            bool exists = entries.TryGetValue(target, out Entry entry);
            entry ??= new Entry(target);
            List<DispatchHandler> previous = entry.Handlers;
            var next = new List<DispatchHandler>(previous);
            foreach (DispatchHandler handler in added)
            {
                bool validCallback = callerIsInfrastructure
                    ? CodePublicationAuthority.Metadata(handler.Method)
                    : CodePublicationAuthority.DispatchMetadata(handler.Method);
                if (!handler.Method.IsStatic || handler.Method.ContainsGenericParameters || !validCallback)
                    throw new ArgumentException("Dispatcher callback must be registered static metadata: " + handler.Method);
                bool ambiguous = false;
                foreach (DispatchHandler existing in next)
                {
                    if (existing.SameIdentity(handler)) throw new InvalidOperationException("Duplicate dispatcher callback: " + handler.Method);
                    if (existing.Phase == handler.Phase && existing.Priority == handler.Priority && existing.Order == handler.Order)
                        ambiguous = true;
                }
                if (ambiguous) throw new InvalidOperationException("Dispatcher callback order is ambiguous: " + target + " / " + handler.Method);
                next.Add(handler);
            }
            next.Sort((a, b) => a.Priority != b.Priority ? b.Priority.CompareTo(a.Priority) : a.Order.CompareTo(b.Order));
            entry.Handlers = next;
            if (!exists) entries.Add(target, entry);
            ApplyTranspilerDelta(previous, next);
            bool layerAdded = false;
            try
            {
                if (GenericMethodIdentity.Applies(target))
                {
                    entry.Generic ??= new GenericDispatchEntry((MethodInfo)target);
                    entry.Generic.Publish(next);
                    return;
                }
                if (exists) NativeIlGuards.RefreshBody(target);
                else
                {
                    bool retained = NativeIlGuards.Contains(target);
                    NativeIlGuards.RegisterLayer(target, LayerId, LayerOrder, entry.Build);
                    layerAdded = true;
                    if (retained) NativeIlGuards.RefreshBody(target);
                }
                if (NativeIlGuards.InInstallScope)
                {
                    NativeIlGuards.OnDeferredFailure(target, _ =>
                    {
                        List<DispatchHandler> currentHandlers = entry.Handlers;
                        entry.Handlers = previous;
                        if (!exists) entries.Remove(target);
                        ApplyTranspilerDelta(currentHandlers, previous);
                    });
                }
            }
            catch
            {
                List<DispatchHandler> currentHandlers = entry.Handlers;
                entry.Handlers = previous;
                if (!exists) entries.Remove(target);
                // Synchronize transpiler index immediately with entry state before any native rollback call that might throw.
                ApplyTranspilerDelta(currentHandlers, previous);
                if (GenericMethodIdentity.Applies(target))
                    throw;
                if (!exists)
                {
                    if (layerAdded)
                    {
                        NativeIlGuards.RemoveTransform(target, LayerId);
                        NativeIlGuards.RefreshBody(target);
                    }
                }
                else NativeIlGuards.RefreshBody(target);
                throw;
            }
        }

        internal static bool Unregister(MethodBase target, DispatchMethod prefix = null, DispatchMethod postfix = null,
            DispatchMethod transpiler = null, DispatchMethod finalizer = null)
        {
            Core.LibraryCapabilities.RequirePublicationThread();
            if (target == null) return false;
            if (target is MethodInfo info) target = NativeIlGuards.Definition(info);
            if (!entries.TryGetValue(target, out Entry entry)) return false;

            var removed = new List<DispatchHandler>();
            Collect(prefix, DispatchPhase.Prefix); Collect(postfix, DispatchPhase.Postfix);
            Collect(transpiler, DispatchPhase.Transpiler); Collect(finalizer, DispatchPhase.Finalizer);
            if (removed.Count == 0) return false;

            List<DispatchHandler> previous = entry.Handlers;
            var next = new List<DispatchHandler>(previous.Count);
            bool anyRemoved = false;
            for (int i = 0; i < previous.Count; i++)
            {
                DispatchHandler existing = previous[i];
                bool match = false;
                for (int r = 0; r < removed.Count; r++)
                {
                    if (existing.SameIdentity(removed[r])) { match = true; break; }
                }
                if (match) anyRemoved = true;
                else next.Add(existing);
            }
            if (!anyRemoved) return false;

            bool removeEntry = next.Count == 0;
            bool transformRemoved = false;
            entry.Handlers = next;
            ApplyTranspilerDelta(previous, next);
            if (removeEntry) entries.Remove(target);
            try
            {
                if (removeEntry)
                {
                    if (entry.Generic is GenericDispatchEntry generic)
                    {
                        generic.Revert();
                        return true;
                    }
                    transformRemoved = NativeIlGuards.RemoveTransform(target, LayerId);
                    NativeIlGuards.RefreshBody(target);
                    return true;
                }
                if (entry.Generic is GenericDispatchEntry activeGeneric) activeGeneric.Publish(next);
                else NativeIlGuards.RefreshBody(target);
                return true;
            }
            catch
            {
                entry.Handlers = previous;
                if (removeEntry) entries[target] = entry;
                ApplyTranspilerDelta(next, previous);
                if (transformRemoved)
                {
                    try
                    {
                        NativeIlGuards.RegisterLayer(target, LayerId, LayerOrder, entry.Build);
                        NativeIlGuards.RefreshBody(target);
                    }
                    catch { }
                }
                throw;
            }

            void Collect(DispatchMethod callback, DispatchPhase phase)
            {
                if (callback != null) removed.Add(new DispatchHandler { Method = callback.Method, Phase = phase,
                    Priority = callback.priority, Order = callback.order });
            }
        }

        internal static void Refresh(MethodBase target)
        {
            if (target is MethodInfo info) target = NativeIlGuards.Definition(info);
            if (!entries.TryGetValue(target, out Entry entry)) throw new InvalidOperationException("Dispatcher target is not registered: " + target);
            if (entry.Generic is GenericDispatchEntry generic) { generic.Publish(entry.Handlers); return; }
            NativeIlGuards.RefreshBody(target);
        }

        internal static DynamicMethod Source(MethodBase target)
        {
            if (target is MethodInfo info) target = NativeIlGuards.Definition(info);
            if (!entries.TryGetValue(target, out Entry entry) || !entry.Handlers.Any(h => h.Phase == DispatchPhase.Transpiler))
                return IndependentIl.Clone(target);
            DynamicMethod body = IndependentIl.New(target);
            body.InitLocals = NativeRuntime.SourceBody(target).InitLocals;
            ILGenerator il = body.GetILGenerator();
            EmitSource(target, il, entry.Handlers);
            return body;
        }

        internal static void EmitSource(MethodBase target, ILGenerator il, IReadOnlyList<DispatchHandler> handlers,
            Func<OpCode, MethodBase, bool> runtimeCall = null)
        {
            IEnumerable<CodeInstruction> code = PortableIlEmitter.ReadInstructions(target, il);
            foreach (DispatchHandler handler in handlers)
            {
                if (handler.Phase != DispatchPhase.Transpiler) continue;
                var parameters = handler.Parameters;
                var arguments = new object[parameters.Length];
                for (int i = 0; i < parameters.Length; i++)
                {
                    ParameterInfo p = parameters[i];
                    arguments[i] = p.ParameterType == typeof(ILGenerator) ? il
                        : p.ParameterType == typeof(MethodBase) || p.ParameterType == typeof(MethodInfo) ? target
                        : typeof(IEnumerable<CodeInstruction>).IsAssignableFrom(p.ParameterType) ? code
                        : throw new ArgumentException("Unsupported instruction transformer argument: " + p);
                }
                code = ((IEnumerable<CodeInstruction>)DispatchMetadata.Invoke(handler.Method, arguments)).ToList();
            }
            PortableIlEmitter.EmitInstructions(il, code, runtimeCall);
        }

        private static void ApplyTranspilerDelta(List<DispatchHandler> removedFrom, List<DispatchHandler> addedTo)
        {
            // Increment addedTo before decrementing removedFrom so shared transpilers never transiently drop to 0.
            if (addedTo != null)
            {
                for (int i = 0; i < addedTo.Count; i++)
                {
                    DispatchHandler h = addedTo[i];
                    if (h.Phase != DispatchPhase.Transpiler || h.Method == null) continue;
                    registeredTranspilerCounts.AddOrUpdate(h.Method, 1, static (_, c) => c + 1);
                }
            }
            if (removedFrom != null)
            {
                for (int i = 0; i < removedFrom.Count; i++)
                {
                    DispatchHandler h = removedFrom[i];
                    if (h.Phase != DispatchPhase.Transpiler || h.Method == null) continue;
                    if (registeredTranspilerCounts.TryGetValue(h.Method, out int count))
                    {
                        if (count <= 1) registeredTranspilerCounts.TryRemove(h.Method, out _);
                        else registeredTranspilerCounts[h.Method] = count - 1;
                    }
                }
            }
        }

        internal static bool IsRegisteredTranspiler(MethodBase method)
            => method != null && registeredTranspilerCounts.TryGetValue(method, out int count) && count > 0;

        // Foreign Harmony wrappers consume the same transformation plan without owning its registration.
        internal static void IncludeTransforms(MethodBase target, ref List<MethodInfo> transformers)
        {
            MethodBase patchedView = target;
            if (target is MethodInfo info) target = NativeIlGuards.Definition(info);
            if (!entries.TryGetValue(target, out Entry entry)) return;
            DispatchHandler[] own = entry.Handlers.Where(h => h.Phase == DispatchPhase.Transpiler).ToArray();
            if (own.Length == 0) return;
            var priorities = Harmony.GetPatchInfo(patchedView)?.Transpilers.GroupBy(p => p.PatchMethod).ToDictionary(g => g.Key, g => g.Max(p => p.priority))
                ?? new Dictionary<MethodInfo, int>();
            var merged = transformers.Select((m, i) => (Method: m, Priority: priorities.TryGetValue(m, out int p) ? p : 400, Order: i, Own: false)).ToList();
            foreach (DispatchHandler handler in own)
                if (!merged.Any(m => m.Method == handler.Method)) merged.Add((handler.Method, handler.Priority, handler.Order, true));
            transformers = merged.OrderByDescending(m => m.Priority).ThenBy(m => m.Own).ThenBy(m => m.Order).Select(m => m.Method).ToList();
        }
    }
}
