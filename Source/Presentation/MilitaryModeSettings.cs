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
                    bool offscreen = LibraryMod.Mechanics.OffscreenRenderDefense;
                    DrawIndentedCheckbox(listing, 24f, "Lihuat_OffscreenRenderDefense".Translate(), ref offscreen, "Lihuat_OffscreenRenderDefenseTip".Translate());
                    if (offscreen != LibraryMod.Mechanics.OffscreenRenderDefense)
                        LibraryMod.SelectOffscreenRenderDefense(offscreen);
                }
                bool renderChanged = LibraryMod.Mechanics.RenderDefense != LibraryMod.RenderDefenseActive
                    || (renderDefense && (LibraryMod.Mechanics.StrictRenderDefense != LibraryMod.StrictRenderDefenseActive
                        || LibraryMod.Mechanics.OffscreenRenderDefense != LibraryMod.OffscreenRenderDefenseActive));
                if (active && renderChanged)
                    listing.Label("Lihuat_RenderDefenseRestart".Translate());

                bool strictNative = LibraryMod.Mechanics.StrictNativeMode;
                DrawIndentedCheckbox(listing, 12f, "Lihuat_StrictNativeMode".Translate(), ref strictNative, "Lihuat_StrictNativeModeTip".Translate());
                if (strictNative != LibraryMod.Mechanics.StrictNativeMode)
                    LibraryMod.SelectStrictNativeMode(strictNative);
                if (active && LibraryMod.Mechanics.StrictNativeMode != LibraryMod.StrictNativeModeActive)
                    DrawIndentedLabel(listing, 24f, "Lihuat_SubModeRestart".Translate());

                bool nuclear = LibraryMod.Mechanics.NuclearMode;
                bool nuclearDraft = nuclear;
                DrawIndentedCheckbox(listing, 12f, "Lihuat_NuclearMode".Translate(), ref nuclearDraft, "Lihuat_NuclearModeTip".Translate(), warningTint: true);
                if (nuclearDraft != nuclear)
                {
                    if (nuclearDraft)
                        ShowNuclearWarningDialog();
                    else
                        LibraryMod.SelectNuclearMode(false);
                }

                if (LibraryMod.NuclearModeActive)
                    DrawIndentedLabel(listing, 24f, "Lihuat_NuclearModeActive".Translate(LibraryMod.StartupActiveModCount, LibraryMod.NuclearModeMaxModCount), new Color(1f, 0.45f, 0.35f));
                else if (LibraryMod.NuclearModeSkippedByModLimit)
                    DrawIndentedLabel(listing, 24f, "Lihuat_NuclearModeSkippedLimit".Translate(LibraryMod.StartupActiveModCount, LibraryMod.NuclearModeMaxModCount), Color.yellow);
                else if (active && LibraryMod.Mechanics.NuclearMode != LibraryMod.NuclearModeConfigured)
                    DrawIndentedLabel(listing, 24f, "Lihuat_NuclearModeRestart".Translate(LibraryMod.NuclearModeMaxModCount));

                if (LibraryMod.Mechanics.NuclearMode || LibraryMod.NuclearModeActive)
                {
                    Rect btnRect = listing.GetRect(28f);
                    btnRect.xMin += 24f;
                    btnRect.width = Mathf.Min(btnRect.width, 260f);
                    if (Widgets.ButtonText(btnRect, "Lihuat_NuclearWhitelistButton".Translate()))
                        Find.WindowStack.Add(new NuclearWhitelistWindow());
                    listing.Gap(listing.verticalSpacing);
                }
            }
            return selected;
        }

        private static void ShowNuclearWarningDialog()
        {
            var dialog = new Dialog_MessageBox(
                "Lihuat_NuclearModeWarningBody".Translate(LibraryMod.NuclearModeMaxModCount),
                "Lihuat_NuclearModeConfirmAccept".Translate(),
                () => LibraryMod.SelectNuclearMode(true),
                "Lihuat_NuclearModeConfirmCancel".Translate(),
                null,
                "Lihuat_NuclearModeWarningTitle".Translate(),
                buttonADestructive: true);
            Find.WindowStack.Add(dialog);
        }

        private static void DrawIndentedLabel(Listing_Standard listing, float indent, string text, Color? color = null)
        {
            float width = Math.Max(0f, listing.ColumnWidth - indent);
            float height = Text.CalcHeight(text, width);
            Rect rect = listing.GetRect(height);
            rect.xMin += indent;
            Color prev = GUI.color;
            if (color.HasValue) GUI.color = color.Value;
            Widgets.Label(rect, text);
            GUI.color = prev;
            listing.Gap(listing.verticalSpacing);
        }

        private static void DrawIndentedCheckbox(Listing_Standard listing, float indent, string label, ref bool checkOn, string tooltip, bool warningTint = false)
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
            Color prev = GUI.color;
            if (warningTint) GUI.color = new Color(1f, 0.55f, 0.4f);
            Widgets.CheckboxLabeled(rect, label, ref checkOn);
            GUI.color = prev;
            listing.Gap(listing.verticalSpacing);
        }
    }
}
