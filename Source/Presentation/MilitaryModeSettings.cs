using System;
using LihuatLib.Configuration;
using UnityEngine;
using Verse;

namespace LihuatLib.Presentation
{
    internal static class MilitaryModeSettings
    {
        internal static bool Draw(Listing_Standard listing, bool selected)
        {
            listing.CheckboxLabeled("Lihuat_MilitaryMode".Translate(), ref selected, "Lihuat_MilitaryModeTip".Translate());
            bool active = HighMechanismPolicy.Disabled == HighMechanism.None;
            listing.Label((active ? "Lihuat_MilitaryModeActive" : "Lihuat_StandardModeActive").Translate());
            if (selected != active) listing.Label("Lihuat_MilitaryModeRestart".Translate());
            if (selected)
            {
                bool renderDefense = LibraryMod.Mechanics.RenderDefense;
                listing.CheckboxLabeled("Lihuat_RenderDefense".Translate(), ref renderDefense, "Lihuat_RenderDefenseTip".Translate());
                if (renderDefense != LibraryMod.Mechanics.RenderDefense)
                    LibraryMod.SelectRenderDefense(renderDefense);
                if (renderDefense)
                {
                    bool strictRenderDefense = LibraryMod.Mechanics.StrictRenderDefense;
                    DrawIndentedCheckbox(listing, 24f, "Lihuat_StrictRenderDefense".Translate(), ref strictRenderDefense, "Lihuat_StrictRenderDefenseTip".Translate());
                    if (strictRenderDefense != LibraryMod.Mechanics.StrictRenderDefense)
                        LibraryMod.SelectStrictRenderDefense(strictRenderDefense);
                }
                bool renderChanged = LibraryMod.Mechanics.RenderDefense != LibraryMod.RenderDefenseActive
                    || (LibraryMod.Mechanics.RenderDefense && LibraryMod.Mechanics.StrictRenderDefense != LibraryMod.StrictRenderDefenseActive);
                if (active && renderChanged)
                    listing.Label("Lihuat_RenderDefenseRestart".Translate());
            }
            return selected;
        }

        private static void DrawIndentedCheckbox(Listing_Standard listing, float indent, string label, ref bool checkOn, string tooltip)
        {
            float width = Math.Max(0f, listing.ColumnWidth - indent);
            float height = Text.CalcHeight(label, width);
            Rect rect = listing.GetRect(height);
            rect.xMin += indent;
            if (!tooltip.NullOrEmpty())
            {
                if (Mouse.IsOver(rect)) Widgets.DrawHighlight(rect);
                TooltipHandler.TipRegion(rect, tooltip);
            }
            Widgets.CheckboxLabeled(rect, label, ref checkOn);
            listing.Gap(listing.verticalSpacing);
        }
    }
}
