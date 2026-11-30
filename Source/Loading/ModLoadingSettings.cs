using System.IO;
using System.Xml;
using LihuatLib.Configuration;
using Verse;

namespace LihuatLib.Loading
{
    internal static class ModLoadingSettings
    {
        internal static MechanismSettings Read()
        {
            string modRoot = Directory.GetParent(Directory.GetParent(typeof(ModLoadingSettings).Assembly.Location).FullName).Parent.FullName;
            string path = Path.Combine(GenFilePaths.ConfigFolderPath, "Mod_" + Path.GetFileName(modRoot) + "_LibraryMod.xml");
            var settings = new MechanismSettings();
            if (!File.Exists(path)) return settings;
            var document = new XmlDocument { XmlResolver = null };
            document.Load(path);
            XmlNode selected = document.SelectSingleNode("/SettingsBlock/ModSettings/militaryMode");
            if (selected != null) settings.SelectMilitaryMode(bool.Parse(selected.InnerText));
            return settings;
        }
    }
}
