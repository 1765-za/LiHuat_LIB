using System;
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
            XmlNode options = document.SelectSingleNode("/SettingsBlock/ModSettings");
            if (bool.TryParse(options?["militaryMode"]?.InnerText, out bool militaryMode)) settings.SelectMilitaryMode(militaryMode);
            if (bool.TryParse(options?["renderDefense"]?.InnerText, out bool renderDefense)) settings.SelectRenderDefense(renderDefense);
            settings.LoadAnalysisSettings(
                Enum.TryParse(options?["analysisScanner"]?.InnerText, out AnalysisScanner scanner) ? scanner : MechanismSettings.DefaultScanner,
                Enum.TryParse(options?["protectionInstaller"]?.InnerText, out ProtectionInstaller installer) ? installer : MechanismSettings.DefaultInstaller,
                long.TryParse(options?["analysisCacheRevision"]?.InnerText, out long revision) ? revision : 0L);
            return settings;
        }
    }
}
