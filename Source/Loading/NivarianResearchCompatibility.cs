using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using HarmonyLib;
using LihuatLib.Dispatching;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static class NivarianResearchCompatibility
    {
        private const string Package = "keeptpa.NivarianRace";
        private const string Patches = "Nivarian_Race.Code.Features.UplinkResearch.Patches.";
        private delegate void PrepareProject(ref XmlNode node, out bool converted);
        private delegate void FinishProject(XmlNode node, LoadableXmlAsset asset, bool converted, ref Def result);
        private delegate bool LookupProject(Type type, string name, ref Def result);

        private static PrepareProject prepare;
        private static FinishProject finish;
        private static LookupProject lookup;
        private static Func<IEnumerable<ResearchProjectDef>> projects;
        private static Func<string, ResearchProjectDef> namedProject;
        private static readonly Dictionary<string, ResearchProjectDef> aliases = new(StringComparer.Ordinal);

        internal static void Install(ModRegistrationSession session)
        {
            if (prepare != null) return;
            ModContentPack pack = session.Packs.FirstOrDefault(p => string.Equals(p.PackageId, Package, StringComparison.OrdinalIgnoreCase));
            Assembly assembly = pack?.assemblies.loadedAssemblies.FirstOrDefault(a => a.GetName().Name == "Nivarian_Race");
            Type projectType = assembly?.GetType("Nivarian.UplinkProjectDef");
            if (projectType?.BaseType != typeof(Def)) return;

            Type loader = assembly.GetType(Patches + "UplinkProjectLoading");
            Type references = assembly.GetType(Patches + "UplinkProjectReferences");
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var before = loader?.GetMethod("Prefix", flags)?.CreateDelegate<PrepareProject>();
            var after = loader?.GetMethod("Postfix", flags)?.CreateDelegate<FinishProject>();
            var find = references?.GetMethod("Prefix", flags)?.CreateDelegate<LookupProject>();
            var list = projectType.GetProperty("Projects")?.GetMethod?.CreateDelegate<Func<IEnumerable<ResearchProjectDef>>>();
            var named = projectType.GetMethod("NamedProject")?.CreateDelegate<Func<string, ResearchProjectDef>>();
            if (before == null || after == null || find == null || list == null || named == null) return;

            prepare = before;
            finish = after;
            lookup = find;
            projects = list;
            namedProject = named;
            // Attach only the research callbacks above the protected XML and database bodies.
            using var scope = NativeIlGuards.InstallScope();
            NativeDispatcher.Register(AccessTools.DeclaredMethod(typeof(DirectXmlToObjectNew), nameof(DirectXmlToObjectNew.DefFromNodeNew)),
                prefix: Handler(nameof(BeforeRead)), postfix: Handler(nameof(AfterRead)));
            NativeDispatcher.Register(AccessTools.DeclaredMethod(typeof(GenDefDatabase), nameof(GenDefDatabase.GetDef)),
                prefix: Handler(nameof(Resolve)));
            NativeDispatcher.Register(AccessTools.DeclaredMethod(typeof(GenDefDatabase), nameof(GenDefDatabase.GetDefSilentFail)),
                prefix: Handler(nameof(Resolve)));
            NativeDispatcher.Register(AccessTools.DeclaredMethod(typeof(DirectXmlCrossRefLoader), nameof(DirectXmlCrossRefLoader.ResolveAllWantedCrossReferences)),
                prefix: Handler(nameof(PublishAliases)));
            scope.Commit();
        }

        private static DispatchMethod Handler(string name) => new(typeof(NivarianResearchCompatibility), name) { order = 42410 };

        private static void BeforeRead(ref XmlNode __0, out bool __state)
        {
            __state = false;
            if (__0?.Name is "Nivarian.UplinkProjectDef" or "UplinkProjectDef")
                prepare(ref __0, out __state);
        }

        private static void AfterRead(XmlNode __0, LoadableXmlAsset __1, bool __state, ref Def __result)
        {
            if (__state || __result is ResearchProjectDef)
                finish(__0, __1, __state, ref __result);
        }

        private static void PublishAliases()
        {
            var type = typeof(DefDatabase<ResearchProjectDef>);
            var database = DefinitionLoadBoundary.Registry.For(type);
            var names = (Dictionary<string, ResearchProjectDef>)AccessTools.Field(type, "defsByName").GetValue(null);
            foreach (var pair in aliases)
            {
                if (ReferenceEquals(namedProject(pair.Key), pair.Value)) continue;
                if (!database.Accepted.ContainsKey(pair.Key) && names.TryGetValue(pair.Key, out var current)
                    && ReferenceEquals(current, pair.Value))
                {
                    using var write = new DefinitionWriteScope(database);
                    names.Remove(pair.Key);
                }
                aliases.Remove(pair.Key);
            }

            foreach (ResearchProjectDef project in projects())
            {
                string name = project?.defName;
                if (string.IsNullOrEmpty(name) || names.ContainsKey(name) || database.Accepted.ContainsKey(name)
                    || !ReferenceEquals(namedProject(name), project)) continue;
                // Only add the exact wrapped project. No external callback runs in the database write scope.
                using (new DefinitionWriteScope(database))
                    names.Add(name, project);
                aliases[name] = project;
            }
        }

        private static bool Resolve(Type __0, string __1, ref Def __result) =>
            __0 != typeof(ResearchProjectDef) || lookup(__0, __1, ref __result);
    }
}
