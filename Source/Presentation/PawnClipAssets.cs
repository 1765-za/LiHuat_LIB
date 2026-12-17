using System.IO;
using System.Collections.Generic;
using UnityEngine;

namespace LihuatLib.Presentation
{
    public enum PawnClipKind { VioletCharge, FacetShield }

    internal static class PawnClipAssets
    {
        private static readonly AssetBundle bundle = LibraryAssetBundles.Require("lihuatpawnclips", "Lihuat pawn clip asset bundle is missing");
        private static readonly Dictionary<string, Texture> sequences = new Dictionary<string, Texture>();
        private static readonly Dictionary<string, List<Waylith.Rendering.Texture2D>> pending = new();

        internal static bool PrepareNextFrame(string name)
        {
            if (sequences.ContainsKey(name)) return true;
            if (!pending.TryGetValue(name, out var layers))
                pending.Add(name, layers = new List<Waylith.Rendering.Texture2D>(SequenceTexture.FrameCount));
            if (layers.Count == SequenceTexture.FrameCount)
            {
                Frames(name);
                return true;
            }
            SequenceTexture.AppendLayer(bundle, name, layers);
            return false;
        }

        internal static bool Complete(string name) => sequences.ContainsKey(name);
        internal static SequenceTexture ShieldImpact() => SequenceTexture.ShieldImpact(bundle);

        internal static Texture Frames(string name)
        {
            if (sequences.TryGetValue(name, out Texture texture)) return texture;
            pending.TryGetValue(name, out var layers);
            texture = new SequenceTexture(bundle, name, layers);
            sequences.Add(name, texture);
            pending.Remove(name);
            return texture;
        }
        internal static T Load<T>(string name) where T:Object
        {
            T asset=bundle.LoadAsset<T>(name);
            if(asset==null)throw new InvalidDataException("Missing pawn clip asset: "+name);
            return asset;
        }
    }
}
