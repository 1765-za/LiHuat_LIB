using System;
using System.Collections.Generic;
using System.Xml;
using Verse;

namespace LihuatLib.Loading
{
    internal static partial class DefinitionXmlProtection
    {
        private sealed class XmlChanges : IDisposable
        {
            private readonly XmlDocument document;
            private readonly XmlElement root;
            private readonly bool trackEdits;
            internal readonly HashSet<XmlNode> Touched = new();
            internal readonly HashSet<XmlNode> Inserted = new();
            internal readonly Dictionary<XmlNode, XmlNode> Removed = new();

            internal XmlChanges(XmlDocument document, bool trackEdits)
            {
                this.document = document;
                this.trackEdits = trackEdits;
                root = document.DocumentElement;
                document.NodeInserted += OnInserted;
                document.NodeRemoving += OnRemoving;
                if (trackEdits) document.NodeChanged += OnChanged;
            }

            public void Dispose()
            {
                document.NodeInserted -= OnInserted;
                document.NodeRemoving -= OnRemoving;
                if (trackEdits) document.NodeChanged -= OnChanged;
            }

            private void OnInserted(object sender, XmlNodeChangedEventArgs e)
            {
                if (e.NewParent == root)
                {
                    if (e.Node.NodeType == XmlNodeType.Element) Inserted.Add(e.Node);
                }
                else if (trackEdits) Touch(e.NewParent);
            }

            private void OnRemoving(object sender, XmlNodeChangedEventArgs e)
            {
                if (e.OldParent == root)
                {
                    if (e.Node.NodeType != XmlNodeType.Element) return;
                    Removed[e.Node] = e.Node.NextSibling;
                    Touched.Add(e.Node);
                }
                else if (trackEdits) Touch(e.OldParent);
            }

            private void OnChanged(object sender, XmlNodeChangedEventArgs e) => Touch(e.Node);

            private void Touch(XmlNode node)
            {
                while (node != null)
                {
                    XmlNode parent = node is XmlAttribute attr ? attr.OwnerElement : node.ParentNode;
                    if (parent == root)
                    {
                        if (node.NodeType == XmlNodeType.Element) Touched.Add(node);
                        return;
                    }
                    node = parent;
                }
            }

            private static void AddUnique(Dictionary<(string Tag, string Def, string Name), XmlNode> nodes, XmlNode node)
            {
                string defName = ReadChildText(node, "defName");
                string name = string.IsNullOrEmpty(defName) ? node.Attributes?["Name"]?.Value : null;
                if (string.IsNullOrEmpty(defName) && string.IsNullOrEmpty(name)) return;
                var key = (node.Name, defName, name);
                if (!nodes.TryAdd(key, node)) nodes[key] = null;
            }

            internal void RebindAssets(Dictionary<XmlNode, LoadableXmlAsset> assets, ProtectedIndex index, bool accepting)
            {
                if (assets == null || Removed.Count == 0) return;
                var previous = new Dictionary<(string Tag, string Def, string Name), XmlNode>();
                var replacements = new Dictionary<(string Tag, string Def, string Name), XmlNode>();
                foreach (XmlNode node in Removed.Keys)
                {
                    if (node.ParentNode != root && assets.TryGetValue(node, out var asset)
                        && IsOfficialOrProtected(asset?.mod)) AddUnique(previous, node);
                }
                foreach (XmlNode node in Inserted)
                    if (node.ParentNode == root && !assets.ContainsKey(node)) AddUnique(replacements, node);

                // RimWorld keys assets by node reference. Only a one-to-one replacement can inherit that reference's owner.
                foreach (var pair in previous)
                {
                    XmlNode oldNode = pair.Value;
                    if (oldNode == null || !replacements.TryGetValue(pair.Key, out XmlNode replacement) || replacement == null)
                        continue;
                    if (!accepting && index.ByNode.TryGetValue(oldNode, out ProtectedDefSnapshot snap))
                    {
                        if (!SatisfiesProtectedInvariants(replacement, snap))
                        {
                            root.RemoveChild(replacement);
                            continue;
                        }
                        index.RebindNode(snap, oldNode, replacement);
                        Touched.Add(replacement);
                    }
                    assets[replacement] = assets[oldNode];
                }
                foreach (XmlNode node in Removed.Keys)
                    if (node.ParentNode != root && assets.TryGetValue(node, out var asset)
                        && IsOfficialOrProtected(asset?.mod)) assets.Remove(node);
            }
        }
    }
}
