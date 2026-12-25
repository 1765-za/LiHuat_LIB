using System.Collections.Generic;
using LihuatLib.Mechanisms;
using UnityEngine;
using Verse;

namespace LihuatLib.Presentation
{
    internal sealed class NuclearWhitelistWindow : Window
    {
        private readonly struct ModRow
        {
            internal readonly string PackageId;
            internal readonly string DisplayLabel;
            internal readonly string BuiltinLabel;
            internal readonly bool Builtin;

            internal ModRow(string packageId, string displayLabel, string builtinLabel, bool builtin)
            {
                PackageId = packageId;
                DisplayLabel = displayLabel;
                BuiltinLabel = builtinLabel;
                Builtin = builtin;
            }
        }

        private readonly List<ModRow> rows = new();
        private Vector2 scroll;
        private float contentHeight;
        public override Vector2 InitialSize => new Vector2(580f, Mathf.Min(620f, UI.screenHeight - 80f));

        internal NuclearWhitelistWindow()
        {
            forcePause = true;
            doCloseX = true;
            absorbInputAroundWindow = true;
            closeOnAccept = false;
            BuildSnapshot();
        }

        private void BuildSnapshot()
        {
            List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
            if (mods == null) return;
            string builtinSuffix = " - " + "Lihuat_NuclearWhitelistBuiltin".Translate();
            for (int i = 0; i < mods.Count; i++)
            {
                ModContentPack mod = mods[i];
                if (mod == null) continue;
                string pkg = mod.PackageIdPlayerFacing ?? mod.PackageId ?? string.Empty;
                string label = mod.Name + " (" + pkg + ")";
                bool builtin = NuclearModeBoundary.IsBuiltinWhitelistedMod(mod);
                rows.Add(new ModRow(pkg, label, builtin ? label + builtinSuffix : null, builtin));
            }
        }

        public override void DoWindowContents(Rect rect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, rect.width - 30f, 34f), "Lihuat_NuclearWhitelistTitle".Translate());
            Text.Font = GameFont.Small;

            Widgets.Label(new Rect(0f, 36f, rect.width, 44f), "Lihuat_NuclearWhitelistDescription".Translate(LibraryMod.NuclearModeMaxModCount));

            var viewport = new Rect(0f, 86f, rect.width, rect.height - 130f);
            var content = new Rect(0f, 0f, viewport.width - 18f, Mathf.Max(viewport.height, contentHeight));
            Widgets.BeginScrollView(viewport, ref scroll, content);
            var listing = new Listing_Standard();
            listing.Begin(content);
            try
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    ModRow row = rows[i];
                    if (row.Builtin)
                    {
                        Rect rowRect = listing.GetRect(26f);
                        Color prev = GUI.color;
                        GUI.color = new Color(0.65f, 0.9f, 0.7f);
                        Widgets.Label(rowRect, row.BuiltinLabel);
                        GUI.color = prev;
                        listing.Gap(2f);
                    }
                    else
                    {
                        bool allowed = LibraryMod.Mechanics.IsNuclearWhitelistedPackage(row.PackageId);
                        bool next = allowed;
                        listing.CheckboxLabeled(row.DisplayLabel, ref next);
                        if (next != allowed)
                            LibraryMod.SetNuclearWhitelistEntry(row.PackageId, next);
                    }
                }
            }
            finally
            {
                contentHeight = listing.CurHeight;
                listing.End();
                Widgets.EndScrollView();
            }

            if (Widgets.ButtonText(new Rect(rect.width - 140f, rect.height - 34f, 140f, 34f), "Close".Translate()))
                Close();
        }
    }
}
