using System;
using System.Collections.Generic;
using System.Xml;

namespace LihuatLib.Loading
{
    internal sealed class DefinitionXmlList
    {
        private readonly record struct ItemKey(string Tag, string Class, string Comp, string Verb)
        {
            internal static ItemKey From(XmlNode node) => new(node.Name, node.Attributes?["Class"]?.Value.Trim(),
                node["compClass"]?.InnerText.Trim(), node["verbClass"]?.InnerText.Trim());
        }

        private sealed class Item
        {
            internal readonly ItemKey Key;
            internal XmlNode Live;
            internal XmlNode Accepted;

            internal Item(XmlNode node)
            {
                Key = ItemKey.From(node);
                Accept(node);
            }

            internal void Accept(XmlNode node)
            {
                Live = node;
                Accepted = node.CloneNode(true);
            }
        }

        private readonly string name;
        private readonly List<Item> items = new();

        internal DefinitionXmlList(XmlNode container)
        {
            name = container.Name;
            foreach (XmlNode node in container.ChildNodes)
                if (node.NodeType == XmlNodeType.Element) items.Add(new Item(node));
        }

        internal bool IsPresentIn(XmlNode definition)
        {
            if (items.Count == 0) return true;
            XmlNode container = definition[name];
            if (container == null) return false;
            var counts = new Dictionary<ItemKey, int>();
            foreach (XmlNode node in container.ChildNodes)
            {
                if (node.NodeType != XmlNodeType.Element) continue;
                ItemKey key = ItemKey.From(node);
                counts.TryGetValue(key, out int count);
                counts[key] = count + 1;
            }
            foreach (Item item in items)
            {
                if (!counts.TryGetValue(item.Key, out int remaining) || remaining == 0) return false;
                counts[item.Key] = remaining - 1;
            }
            return true;
        }

        internal bool Reconcile(XmlNode definition)
        {
            if (items.Count == 0) return false;
            XmlNode container = definition[name] ?? definition.AppendChild(definition.OwnerDocument.CreateElement(name));
            bool changed = false;
            foreach (Item item in items)
            {
                if (item.Live.ParentNode != container || ItemKey.From(item.Live) == item.Key) continue;
                container.ReplaceChild(item.Accepted.CloneNode(true), item.Live);
                changed = true;
            }
            var available = new List<(XmlNode Node, ItemKey Key)>();
            foreach (XmlNode node in container.ChildNodes)
                if (node.NodeType == XmlNodeType.Element) available.Add((node, ItemKey.From(node)));

            var matched = new XmlNode[items.Count];
            var used = new bool[available.Count];
            // Preserve identities across edits. A rebuilt container can retain only the XML of its surviving items.
            for (int pass = 0; pass < 3; pass++)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (matched[i] != null) continue;
                    Item item = items[i];
                    for (int j = 0; j < available.Count; j++)
                    {
                        if (used[j] || item.Key != available[j].Key) continue;
                        XmlNode node = available[j].Node;
                        if (pass == 0 && node != item.Live) continue;
                        if (pass == 1 && !string.Equals(item.Accepted.OuterXml, node.OuterXml, StringComparison.Ordinal)) continue;
                        used[j] = true;
                        matched[i] = node;
                        break;
                    }
                }
            }

            var slots = new List<XmlNode>(items.Count);
            for (int i = 0; i < available.Count; i++)
                if (used[i]) slots.Add(available[i].Node);
            changed |= RestoreOrder(container, slots, matched);
            for (int i = 0; i < items.Count; i++)
            {
                XmlNode node = matched[i];
                if (node == null)
                {
                    node = items[i].Accepted.CloneNode(true);
                    XmlNode next = null;
                    for (int j = i + 1; j < matched.Length; j++)
                        if (matched[j] != null) { next = matched[j]; break; }
                    if (next != null) container.InsertBefore(node, next);
                    else if (i > 0) container.InsertAfter(node, matched[i - 1]);
                    else container.AppendChild(node);
                    matched[i] = node;
                    changed = true;
                }
                items[i].Accept(node);
            }
            return changed;
        }

        private static bool RestoreOrder(XmlNode container, List<XmlNode> slots, XmlNode[] matched)
        {
            int pos = 0;
            bool ordered = true;
            foreach (XmlNode node in matched)
                if (node != null && node != slots[pos++]) { ordered = false; break; }
            if (ordered) return false;

            // Removing from the back leaves each slot anchored to the next unrelated node.
            for (int i = slots.Count - 1; i >= 0; i--)
            {
                XmlNode node = slots[i];
                slots[i] = node.NextSibling;
                container.RemoveChild(node);
            }
            pos = 0;
            foreach (XmlNode node in matched)
                if (node != null) container.InsertBefore(node, slots[pos++]);
            return true;
        }
    }
}
