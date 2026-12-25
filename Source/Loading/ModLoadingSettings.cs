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
            string sanitized = GenText.SanitizeFilename("Mod_" + Path.GetFileName(modRoot) + "_LibraryMod.xml");
            string path = Path.Combine(GenFilePaths.ConfigFolderPath, sanitized);
            var settings = new MechanismSettings();
            if (!File.Exists(path)) return settings;
            var document = new XmlDocument { XmlResolver = null };
            document.Load(path);
            XmlNode options = document.SelectSingleNode("/SettingsBlock/ModSettings");
            if (bool.TryParse(options?["militaryMode"]?.InnerText, out bool militaryMode)) settings.SelectMilitaryMode(militaryMode);
            if (bool.TryParse(options?["renderDefense"]?.InnerText, out bool renderDefense)) settings.SelectRenderDefense(renderDefense);
            if (bool.TryParse(options?["strictRenderDefense"]?.InnerText, out bool strictRenderDefense)) settings.SelectStrictRenderDefense(strictRenderDefense);
            if (bool.TryParse(options?["offscreenRenderDefense"]?.InnerText, out bool offscreen)) settings.SelectOffscreenRenderDefense(offscreen);
            if (bool.TryParse(options?["strictNativeMode"]?.InnerText, out bool strictNativeMode)) settings.SelectStrictNativeMode(strictNativeMode);
            if (bool.TryParse(options?["nuclearMode"]?.InnerText, out bool nuclearMode)) settings.SelectNuclearMode(nuclearMode);
            XmlNodeList whitelistNodes = options?["nuclearWhitelist"]?.SelectNodes("li");
            if (whitelistNodes != null && whitelistNodes.Count > 0)
            {
                var entries = new string[whitelistNodes.Count];
                for (int i = 0; i < whitelistNodes.Count; i++) entries[i] = whitelistNodes[i]?.InnerText;
                settings.LoadNuclearWhitelist(entries);
            }
            settings.LoadAnalysisSettings(
                Enum.TryParse(options?["analysisScanner"]?.InnerText, out AnalysisScanner scanner) ? scanner : MechanismSettings.DefaultScanner,
                Enum.TryParse(options?["protectionInstaller"]?.InnerText, out ProtectionInstaller installer) ? installer : MechanismSettings.DefaultInstaller,
                long.TryParse(options?["analysisCacheRevision"]?.InnerText, out long revision) ? revision : 0L);
            return settings;
        }
    }
}
