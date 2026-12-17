using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using Layer = Waylith.Rendering.Texture2D;

namespace LihuatLib.Presentation
{
    internal sealed class SequenceTexture : Texture
    {
        internal const int FrameCount = 128;
        public override Waylith.Rendering.Texture2DArray CoreTexture { get; }

        internal static void AppendLayer(AssetBundle bundle, string sequence, List<Layer> layers)
            => layers.Add(ReadLayer(bundle, sequence, layers.Count));

        private static Layer ReadLayer(AssetBundle bundle, string sequence, int index)
        {
            string address = sequence + "_" + index.ToString("D3");
            Texture2D texture = bundle.LoadAsset<Texture2D>(address);
            if (texture == null) throw new InvalidDataException("Missing animation frame: " + address);
            return texture.CoreTexture;
        }

        // PawnClip samples 16 frames/s with an eight-layer lead. Its other sample is
        // clamped to layers 0 and 1 until the end-of-loop blend.
        internal const int FirstImpactLayer = 42;
        internal const int ImpactDepth = 72;

        internal static SequenceTexture ShieldImpact(AssetBundle bundle)
        {
            const string clip = nameof(PawnClipKind.FacetShield);
            var layers = new Layer[ImpactDepth];
            System.Array.Fill(layers, ReadLayer(bundle, clip, 0), 0, FirstImpactLayer);
            layers[1] = ReadLayer(bundle, clip, 1);
            for (int i = FirstImpactLayer; i < layers.Length; i++)
                layers[i] = ReadLayer(bundle, clip, i);
            return new SequenceTexture(clip, layers);
        }

        internal SequenceTexture(AssetBundle bundle, string sequence, List<Layer> layers = null)
            : this(sequence, CompleteLayers(bundle, sequence, layers)) { }

        private static List<Layer> CompleteLayers(AssetBundle bundle, string sequence, List<Layer> layers)
        {
            layers ??= new List<Layer>(FrameCount);
            while (layers.Count < FrameCount) AppendLayer(bundle, sequence, layers);
            return layers;
        }

        private SequenceTexture(string sequence, IReadOnlyList<Layer> layers)
        {
            CoreTexture = Waylith.Rendering.Texture2DArray.CreateStatic(layers, sequence);
            dimension = TextureDimension.Tex2DArray;
            name = sequence;
        }
    }
}
