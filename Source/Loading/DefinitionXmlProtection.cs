using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Xml;
using LihuatLib.Core;
using LihuatLib.Mechanisms;
using Verse;

namespace LihuatLib.Loading
{
    internal static partial class DefinitionXmlProtection
    {
        private static readonly string[] guardedRootAttributes =
        {
            "Class", "ParentName", "Name", "Abstract", "MayRequire", "MayRequireAnyOf"
        };
        private static readonly FieldInfo patchNeverSucceededField =
            typeof(PatchOperation).GetField("neverSucceeded", BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class ProtectedDefSnapshot
        {
            internal XmlNode Node;
            internal XmlNode LastAcceptedClone;
            internal LoadableXmlAsset Asset;
            internal ModContentPack OwnerPack;
            internal string TagName;
            internal string DefName;
            internal string NameAttr;
            internal bool ActiveConcrete;
            internal Dictionary<string, string> RootAttrs;
            internal Dictionary<string, string> ClassElements;
            internal string AbilityVerbClass;
            internal DefinitionXmlList Comps;
            internal DefinitionXmlList Verbs;
        }

        private sealed class ProtectedIndex
        {
            internal readonly Dictionary<XmlNode, ProtectedDefSnapshot> ByNode = new();
            internal readonly Dictionary<(string Tag, string DefName), ModContentPack> ActiveConcreteByKey = new();

            internal void Add(ProtectedDefSnapshot snap)
            {
                ByNode[snap.Node] = snap;
                if (snap.ActiveConcrete && !string.IsNullOrEmpty(snap.DefName))
                    ActiveConcreteByKey[(snap.TagName, snap.DefName)] = snap.OwnerPack;
            }

            internal void RebindNode(ProtectedDefSnapshot snap, XmlNode oldNode, XmlNode newNode)
            {
                if (oldNode != null) ByNode.Remove(oldNode);
                snap.Node = newNode;
                if (newNode != null) ByNode[newNode] = snap;
            }
        }

        private static int evictedProxyDefs;
        private static int restoredHollowedDefs;
        private static int skippedNuclearPatches;
        private static int pinnedInheritedParents;

        internal static int EvictedProxyDefs => Volatile.Read(ref evictedProxyDefs);
        internal static int RestoredHollowedDefs => Volatile.Read(ref restoredHollowedDefs);
        internal static int SkippedNuclearPatches => Volatile.Read(ref skippedNuclearPatches);
        internal static int PinnedInheritedParents => Volatile.Read(ref pinnedInheritedParents);

        internal static string FormatSummary()
            => "xmlEvicted=" + EvictedProxyDefs
                + " xmlRestored=" + RestoredHollowedDefs
                + (PinnedInheritedParents > 0 ? " xmlPinnedParents=" + PinnedInheritedParents : string.Empty)
                + (SkippedNuclearPatches > 0 ? " nuclearXmlSkipped=" + SkippedNuclearPatches : string.Empty);

        internal static bool IsProtectedPack(ModContentPack pack)
        {
            if (pack == null) return false;
            if (ConsumerModDeclaration.UsesLibrary(pack)) return true;
            List<Assembly> loaded = pack.assemblies?.loadedAssemblies;
            if (loaded != null)
            {
                for (int i = 0; i < loaded.Count; i++)
                {
                    if (InfrastructureAssemblies.ContainsUnobserved(loaded[i])) return true;
                }
            }
            return false;
        }

        private static bool IsOfficialOrProtected(ModContentPack pack)
            => pack != null && (pack.IsOfficialMod || IsProtectedPack(pack));

        internal static void ApplyPatches(XmlDocument xmlDoc, Dictionary<XmlNode, LoadableXmlAsset> assetlookup)
        {
            if (xmlDoc?.DocumentElement == null) return;
            List<ModContentPack> mods = LoadedModManager.RunningModsListForReading
                ?? LoadedModManager.RunningMods?.ToList()
                ?? new List<ModContentPack>();
            ProtectedIndex index = CaptureIndexOnly(xmlDoc, assetlookup);
            EvictDuplicates(xmlDoc.DocumentElement, assetlookup, index.ActiveConcreteByKey);

            for (int m = 0; m < mods.Count; m++)
            {
                ModContentPack patchMod = mods[m];
                if (patchMod == null) continue;

                IEnumerable<PatchOperation> patchSeq = patchMod.Patches;
                if (patchSeq == null) continue;

                bool nuclearSkip = NuclearModeBoundary.Active && !NuclearModeBoundary.IsWhitelistedMod(patchMod);
                bool protectedPatcher = IsProtectedPack(patchMod);
                XmlChanges changes = null;
                try
                {
                    foreach (PatchOperation patch in patchSeq)
                    {
                        if (patch == null) continue;
                        if (nuclearSkip)
                        {
                            try { patchNeverSucceededField?.SetValue(patch, false); } catch { }
                            Interlocked.Increment(ref skippedNuclearPatches);
                            continue;
                        }
                        if (changes == null && index.ByNode.Count > 0)
                            changes = new XmlChanges(xmlDoc, trackEdits: !protectedPatcher);
                        try
                        {
                            patch.Apply(xmlDoc);
                        }
                        catch (Exception ex)
                        {
                            Log.Error("Error in patch.Apply(): " + ex);
                        }
                    }
                }
                finally
                {
                    changes?.Dispose();
                }

                if (changes == null) continue;
                changes.RebindAssets(assetlookup, index, protectedPatcher);
                if (protectedPatcher)
                    index = CaptureIndexOnly(xmlDoc, assetlookup);
                else
                    VerifyTouchedNodes(xmlDoc, assetlookup, index, changes,
                        patchMod.PackageIdPlayerFacing ?? patchMod.PackageId ?? "<external>");
            }
        }

        internal static void EnforcePreParseIntegrity(XmlDocument xmlDoc, Dictionary<XmlNode, LoadableXmlAsset> assetlookup)
        {
            XmlElement root = xmlDoc?.DocumentElement;
            if (root == null || assetlookup == null) return;
            var keys = new Dictionary<(string Tag, string DefName), ModContentPack>();
            foreach (XmlNode node in root.ChildNodes)
            {
                if (node.NodeType != XmlNodeType.Element || !assetlookup.TryGetValue(node, out var asset)
                    || !IsProtectedPack(asset?.mod) || IsAbstractNode(node) || !IsNodeActive(node)) continue;
                string name = ReadChildText(node, "defName");
                if (!string.IsNullOrEmpty(name)) keys[(node.Name, name)] = asset.mod;
            }
            EvictDuplicates(root, assetlookup, keys);
            PinShadowedProtectedParents(xmlDoc, assetlookup);
        }

        internal static void ClearCachedPatches()
        {
            List<ModContentPack> mods = LoadedModManager.RunningModsListForReading
                ?? LoadedModManager.RunningMods?.ToList()
                ?? new List<ModContentPack>();
            for (int m = 0; m < mods.Count; m++)
            {
                ModContentPack mod = mods[m];
                if (mod == null) continue;
                bool nuclearSkipped = NuclearModeBoundary.Active && !NuclearModeBoundary.IsWhitelistedMod(mod);
                if (!nuclearSkipped)
                {
                    IEnumerable<PatchOperation> patches = mod.Patches;
                    if (patches != null)
                    {
                        foreach (PatchOperation patch in patches)
                        {
                            try { patch?.Complete(mod.Name); }
                            catch (Exception ex) { Log.Error("Error in patch.Complete(): " + ex); }
                        }
                    }
                }
                mod.ClearPatchesCache();
            }
        }

        private static void EvictDuplicates(XmlElement root, Dictionary<XmlNode, LoadableXmlAsset> assetlookup,
            Dictionary<(string Tag, string DefName), ModContentPack> keys)
        {
            if (keys.Count == 0) return;
            var toEvict = new List<(XmlNode Node, string Reason)>();
            foreach (XmlNode child in root.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;
                if (IsAbstractNode(child)) continue;

                LoadableXmlAsset asset = null;
                assetlookup?.TryGetValue(child, out asset);
                ModContentPack owner = asset?.mod;
                if (IsOfficialOrProtected(owner)) continue;

                string tag = child.Name;
                string defName = ReadChildText(child, "defName");
                if (!string.IsNullOrEmpty(defName)
                    && keys.TryGetValue((tag, defName), out ModContentPack target) && IsNodeActive(child))
                {
                    toEvict.Add((child, tag + "/" + defName + " from " + (owner?.PackageId ?? "<unknown>")
                        + " colliding with protected pack " + target.PackageId));
                }
            }

            for (int i = 0; i < toEvict.Count; i++)
            {
                var (node, reason) = toEvict[i];
                root.RemoveChild(node);
                assetlookup?.Remove(node);
                Interlocked.Increment(ref evictedProxyDefs);
                try { Log.Warning("[LihuatLib.Loading] Evicted proxy-registration XML node: " + reason); } catch { }
            }
        }

        private static void PinShadowedProtectedParents(XmlDocument xmlDoc, Dictionary<XmlNode, LoadableXmlAsset> assetlookup)
        {
            XmlElement root = xmlDoc?.DocumentElement;
            if (root == null || assetlookup == null) return;

            var parentsByName = new Dictionary<string, List<(XmlNode Node, LoadableXmlAsset Asset, ModContentPack Mod)>>(StringComparer.Ordinal);
            var protectedChildren = new List<(XmlElement Elem, ModContentPack Mod, string ParentName)>();

            foreach (XmlNode child in root.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element || child is not XmlElement elem) continue;
                if (!MeetsDependencies(elem)) continue;

                assetlookup.TryGetValue(elem, out LoadableXmlAsset asset);
                ModContentPack mod = asset?.mod;

                string nameAttr = elem.GetAttribute("Name");
                if (!string.IsNullOrEmpty(nameAttr))
                {
                    if (!parentsByName.TryGetValue(nameAttr, out var list))
                        parentsByName[nameAttr] = list = new List<(XmlNode, LoadableXmlAsset, ModContentPack)>(2);
                    list.Add((elem, asset, mod));
                }

                if (mod != null && IsProtectedPack(mod))
                {
                    string parentName = elem.GetAttribute("ParentName");
                    if (!string.IsNullOrEmpty(parentName))
                        protectedChildren.Add((elem, mod, parentName));
                }
            }

            if (protectedChildren.Count == 0) return;

            var pinnedNames = new Dictionary<(string OrigName, ModContentPack ProviderMod), string>();
            for (int i = 0; i < protectedChildren.Count; i++)
            {
                var (childElem, childMod, parentName) = protectedChildren[i];
                if (!parentsByName.TryGetValue(parentName, out var candidates) || candidates.Count < 2) continue;

                int bestOrder = int.MinValue;
                (XmlNode Node, LoadableXmlAsset Asset, ModContentPack Mod) bestOverall = default;
                int bestProtectedOrder = int.MinValue;
                (XmlNode Node, LoadableXmlAsset Asset, ModContentPack Mod) bestProtected = default;

                for (int k = 0; k < candidates.Count; k++)
                {
                    var cand = candidates[k];
                    if (cand.Mod == null || cand.Mod.loadOrder > childMod.loadOrder) continue;
                    if (cand.Mod.loadOrder > bestOrder)
                    {
                        bestOrder = cand.Mod.loadOrder;
                        bestOverall = cand;
                    }
                    if (IsProtectedPack(cand.Mod) && cand.Mod.loadOrder > bestProtectedOrder)
                    {
                        bestProtectedOrder = cand.Mod.loadOrder;
                        bestProtected = cand;
                    }
                }

                // Only pin when an external non-official mod sits strictly between a protected parent provider
                // and a protected child consumer (childMod itself does not define parentName).
                if (bestProtected.Node == null || bestOverall.Node == null) continue;
                if (bestOverall.Mod == null || IsOfficialOrProtected(bestOverall.Mod)) continue;
                if (bestProtectedOrder >= bestOrder) continue;

                var pinKey = (parentName, bestProtected.Mod);
                if (!pinnedNames.TryGetValue(pinKey, out string aliasName))
                {
                    aliasName = "__LihuatPin_" + parentName + "_" + bestProtected.Mod.loadOrder;
                    while (parentsByName.ContainsKey(aliasName)) aliasName += "_p";

                    XmlNode clonedParent = bestProtected.Node.CloneNode(true);
                    if (clonedParent is XmlElement clonedElem)
                    {
                        clonedElem.SetAttribute("Name", aliasName);
                        clonedElem.SetAttribute("Abstract", "True");
                        XmlNode dupDefName = FindDirectChild(clonedElem, "defName");
                        if (dupDefName != null) clonedElem.RemoveChild(dupDefName);
                    }
                    root.AppendChild(clonedParent);
                    if (bestProtected.Asset != null) assetlookup[clonedParent] = bestProtected.Asset;
                    pinnedNames[pinKey] = aliasName;
                    parentsByName[aliasName] = new List<(XmlNode, LoadableXmlAsset, ModContentPack)> { (clonedParent, bestProtected.Asset, bestProtected.Mod) };
                }

                childElem.SetAttribute("ParentName", aliasName);
                Interlocked.Increment(ref pinnedInheritedParents);
            }
        }

        private static ProtectedIndex CaptureIndexOnly(XmlDocument xmlDoc, Dictionary<XmlNode, LoadableXmlAsset> assetlookup)
        {
            var index = new ProtectedIndex();
            XmlElement root = xmlDoc?.DocumentElement;
            if (root == null || assetlookup == null) return index;

            foreach (XmlNode child in root.ChildNodes)
            {
                if (child.NodeType != XmlNodeType.Element) continue;
                if (!assetlookup.TryGetValue(child, out LoadableXmlAsset asset) || asset?.mod == null) continue;
                if (!IsProtectedPack(asset.mod)) continue;
                index.Add(BuildSnapshot(child, asset));
            }
            return index;
        }

        private static ProtectedDefSnapshot BuildSnapshot(XmlNode node, LoadableXmlAsset asset)
        {
            var rootAttrs = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < guardedRootAttributes.Length; i++)
            {
                string attrName = guardedRootAttributes[i];
                rootAttrs[attrName] = node.Attributes?[attrName]?.Value;
            }

            var classElements = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (XmlNode sub in node.ChildNodes)
            {
                if (sub.NodeType != XmlNodeType.Element) continue;
                if (sub.Name.EndsWith("Class", StringComparison.Ordinal))
                {
                    classElements[sub.Name] = sub.InnerText?.Trim() ?? string.Empty;
                }
            }

            string defName = ReadChildText(node, "defName");
            bool activeConcrete = !string.IsNullOrEmpty(defName) && !IsAbstractNode(node) && IsNodeActive(node);

            return new ProtectedDefSnapshot
            {
                Node = node,
                LastAcceptedClone = node.CloneNode(true),
                Asset = asset,
                OwnerPack = asset.mod,
                TagName = node.Name,
                DefName = defName,
                NameAttr = node.Attributes?["Name"]?.Value,
                ActiveConcrete = activeConcrete,
                RootAttrs = rootAttrs,
                ClassElements = classElements,
                AbilityVerbClass = node["verbProperties"]?["verbClass"]?.InnerText.Trim(),
                Comps = node["comps"] is XmlNode comps ? new DefinitionXmlList(comps) : null,
                Verbs = node["verbs"] is XmlNode verbs ? new DefinitionXmlList(verbs) : null
            };
        }

        private static void VerifyTouchedNodes(XmlDocument document, Dictionary<XmlNode, LoadableXmlAsset> assets,
            ProtectedIndex index, XmlChanges changes, string sourceLabel)
        {
            XmlElement root = document.DocumentElement;
            foreach (XmlNode node in changes.Touched)
            {
                if (!index.ByNode.TryGetValue(node, out ProtectedDefSnapshot snap)) continue;
                bool restored = node.ParentNode != root || snap.TagName != node.Name
                    || (!string.IsNullOrEmpty(snap.DefName) && snap.DefName != ReadChildText(node, "defName"));
                if (restored)
                {
                    XmlNode replacement = snap.LastAcceptedClone.CloneNode(true);
                    if (node.ParentNode == root) root.ReplaceChild(replacement, node);
                    else
                    {
                        changes.Removed.TryGetValue(node, out XmlNode anchor);
                        root.InsertBefore(replacement, anchor?.ParentNode == root ? anchor : null);
                    }
                    assets.Remove(node);
                    assets[replacement] = snap.Asset;
                    index.RebindNode(snap, node, replacement);
                }

                restored |= RepairInvariantsInPlace(document, snap.Node, snap);
                snap.LastAcceptedClone = snap.Node.CloneNode(true);
                if (!restored) continue;
                Interlocked.Increment(ref restoredHollowedDefs);
                Log.Warning("[LihuatLib.Loading] Restored XML Def " + snap.TagName + "/"
                    + (snap.DefName ?? snap.NameAttr ?? "<unnamed>") + " after patch source=" + sourceLabel);
            }

            foreach (XmlNode node in changes.Inserted)
            {
                if (node.ParentNode != root || IsAbstractNode(node)) continue;
                if (assets.TryGetValue(node, out var asset) && IsOfficialOrProtected(asset?.mod)) continue;
                string name = ReadChildText(node, "defName");
                if (string.IsNullOrEmpty(name) || !index.ActiveConcreteByKey.ContainsKey((node.Name, name))
                    || !IsNodeActive(node)) continue;
                root.RemoveChild(node);
                assets.Remove(node);
                Interlocked.Increment(ref restoredHollowedDefs);
                Log.Warning("[LihuatLib.Loading] Removed duplicate XML Def " + node.Name + "/" + name
                    + " after patch source=" + sourceLabel);
            }
        }

        private static bool SatisfiesProtectedInvariants(XmlNode candidate, ProtectedDefSnapshot snap)
        {
            if (candidate is not XmlElement elem) return false;
            foreach (KeyValuePair<string, string> kv in snap.RootAttrs)
            {
                string cur = elem.HasAttribute(kv.Key) ? elem.GetAttribute(kv.Key) : null;
                if (!string.Equals(cur, kv.Value, StringComparison.Ordinal)) return false;
            }
            foreach (KeyValuePair<string, string> kv in snap.ClassElements)
            {
                XmlNode curEl = FindDirectChild(candidate, kv.Key);
                if (curEl == null || !string.Equals(curEl.InnerText?.Trim() ?? string.Empty, kv.Value, StringComparison.Ordinal))
                    return false;
            }
            if (snap.AbilityVerbClass != null && snap.AbilityVerbClass != candidate["verbProperties"]?["verbClass"]?.InnerText.Trim())
                return false;
            return (snap.Comps?.IsPresentIn(candidate) ?? true) && (snap.Verbs?.IsPresentIn(candidate) ?? true);
        }

        private static bool RepairInvariantsInPlace(XmlDocument xmlDoc, XmlNode target, ProtectedDefSnapshot snap)
        {
            bool tampered = false;

            if (target is XmlElement elem)
            {
                foreach (KeyValuePair<string, string> kv in snap.RootAttrs)
                {
                    string cur = elem.HasAttribute(kv.Key) ? elem.GetAttribute(kv.Key) : null;
                    if (!string.Equals(cur, kv.Value, StringComparison.Ordinal))
                    {
                        if (kv.Value == null) elem.RemoveAttribute(kv.Key);
                        else elem.SetAttribute(kv.Key, kv.Value);
                        tampered = true;
                    }
                }
            }

            foreach (KeyValuePair<string, string> kv in snap.ClassElements)
            {
                XmlNode curEl = FindDirectChild(target, kv.Key);
                if (curEl == null)
                {
                    XmlElement added = xmlDoc.CreateElement(kv.Key);
                    added.InnerText = kv.Value;
                    target.AppendChild(added);
                    tampered = true;
                }
                else if (!string.Equals(curEl.InnerText?.Trim() ?? string.Empty, kv.Value, StringComparison.Ordinal))
                {
                    curEl.InnerText = kv.Value;
                    tampered = true;
                }
            }

            if (snap.AbilityVerbClass != null)
            {
                XmlNode props = target["verbProperties"];
                if (props == null)
                {
                    target.AppendChild(snap.LastAcceptedClone["verbProperties"].CloneNode(true));
                    tampered = true;
                }
                else if (props["verbClass"]?.InnerText.Trim() != snap.AbilityVerbClass)
                {
                    XmlNode cls = props["verbClass"] ?? props.AppendChild(xmlDoc.CreateElement("verbClass"));
                    cls.InnerText = snap.AbilityVerbClass;
                    tampered = true;
                }
            }
            if (snap.Comps?.Reconcile(target) == true) tampered = true;
            if (snap.Verbs?.Reconcile(target) == true) tampered = true;
            return tampered;
        }

        // XmlInheritance.TryRegister checks MayRequire before ParseAndProcessXML applies MayRequireAnyOf.
        private static bool MeetsDependencies(XmlNode node)
            => node.Attributes?["MayRequire"] is not XmlAttribute required
                || ModLister.AllModsActiveNoSuffix(required.Value.Split(','));

        private static bool IsNodeActive(XmlNode node)
            => MeetsDependencies(node) && (node.Attributes?["MayRequireAnyOf"] is not XmlAttribute any
                || ModLister.AnyModActiveNoSuffix(any.Value.ToLowerInvariant().Split(',')));

        private static bool IsAbstractNode(XmlNode node)
            => string.Equals(node?.Attributes?["Abstract"]?.Value, "true", StringComparison.OrdinalIgnoreCase);

        private static XmlNode FindDirectChild(XmlNode parent, string name)
        {
            foreach (XmlNode child in parent.ChildNodes)
            {
                if (child.NodeType == XmlNodeType.Element && string.Equals(child.Name, name, StringComparison.Ordinal))
                    return child;
            }
            return null;
        }

        private static string ReadChildText(XmlNode parent, string childName)
            => FindDirectChild(parent, childName)?.InnerText?.Trim();
    }
}
