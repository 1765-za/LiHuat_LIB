using LihuatLib.Configuration;
using UnityEngine;
using Verse;

namespace LihuatLib.Presentation
{
    internal static class ScannerSettings
    {
        internal static void Draw(Listing_Standard listing, LibraryMod owner)
        {
            listing.Label("Lihuat_ScannerTitle".Translate());
            AnalysisScanner selected = LibraryMod.Mechanics.Scanner;
            if (listing.RadioButton("Lihuat_ScannerNormal".Translate(), selected == AnalysisScanner.Normal))
                owner.SelectScanner(AnalysisScanner.Normal);
            if (listing.RadioButton("Lihuat_ScannerLab".Translate(), selected == AnalysisScanner.Lab))
                owner.SelectScanner(AnalysisScanner.Lab);
            if (listing.RadioButton("Lihuat_ScannerNative".Translate(), selected == AnalysisScanner.Native))
                owner.SelectScanner(AnalysisScanner.Native);
            listing.Label(("Lihuat_Scanner" + LibraryMod.Mechanics.Scanner + "Description").Translate());
            listing.Label("Lihuat_ScannerCacheReset".Translate());
            listing.GapLine();
            DrawInstaller(listing, owner);
            if (LibraryMod.Mechanics.Scanner != LibraryMod.ActiveScanner || LibraryMod.Mechanics.Installer != LibraryMod.ActiveInstaller)
                listing.Label("Lihuat_ScannerRestart".Translate());
        }

        private static void DrawInstaller(Listing_Standard listing, LibraryMod owner)
        {
            listing.Label("Lihuat_InstallerTitle".Translate());
            ProtectionInstaller selected = LibraryMod.Mechanics.Installer;
            if (listing.RadioButton("Lihuat_InstallerNormal".Translate(), selected == ProtectionInstaller.Normal))
                owner.SelectInstaller(ProtectionInstaller.Normal);
            bool available = LibraryMod.Mechanics.Scanner == AnalysisScanner.Native;
            bool enabled = GUI.enabled;
            try
            {
                GUI.enabled = enabled && available;
                if (listing.RadioButton("Lihuat_InstallerNative".Translate(), selected == ProtectionInstaller.Native) && GUI.enabled)
                    owner.SelectInstaller(ProtectionInstaller.Native);
            }
            finally { GUI.enabled = enabled; }
            listing.Label(("Lihuat_Installer" + LibraryMod.Mechanics.Installer + "Description").Translate());
            if (!available) listing.Label("Lihuat_InstallerNativeRequiresScanner".Translate());
        }
    }
}
