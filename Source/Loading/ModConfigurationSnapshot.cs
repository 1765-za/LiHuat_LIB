using System;
using System.IO;
using System.Linq;
using System.Xml;

namespace LihuatLib.Loading
{
    internal sealed class ModConfigurationSnapshot
    {
        internal readonly string Path;
        private byte[] accepted;
        internal ModConfigurationSnapshot(string path)
        {
            Path = path;
            accepted = Read();
        }
        internal byte[] Read() => File.Exists(Path) ? File.ReadAllBytes(Path) : null;
        internal string Hash => LoadingJournal.Hash(accepted);
        internal bool Matches(byte[] value) => accepted == null ? value == null : value != null && accepted.AsSpan().SequenceEqual(value);
        internal void Accept(byte[] value) => accepted = value;
        internal void Restore()
        {
            if (accepted == null) { if (File.Exists(Path)) File.Delete(Path); }
            else
            {
                using var output = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.Read);
                output.Write(accepted);
                output.Flush(true);
            }
            if (!Matches(Read())) throw new IOException("The accepted mod configuration could not be restored.");
        }
        internal static string[] Selection(byte[] value)
        {
            if (value == null) return Array.Empty<string>();
            using var stream = new MemoryStream(value, false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var document = new XmlDocument { XmlResolver = null };
            document.Load(reader);
            return document.SelectNodes("/ModsConfigData/activeMods/li").Cast<XmlNode>().Select(node => node.InnerText).ToArray();
        }
    }
}
