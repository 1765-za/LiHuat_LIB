using System;
using System.Collections.Generic;
using LihuatLib.SkillTrees;
using LihuatLib.StarPaths;
using UnityEngine;
using Verse;

namespace LihuatLib.Presentation
{
    public sealed class StarPathWindow : Window
    {
        private static readonly Color VoidBg = new Color(0.040f, 0.058f, 0.096f, 0.98f);
        private static readonly Color Surface = new Color(0.064f, 0.094f, 0.148f, 0.96f);
        private static readonly Color CardBg = new Color(0.090f, 0.130f, 0.200f, 0.95f);
        private static readonly Color CardHover = new Color(0.125f, 0.178f, 0.268f, 0.97f);
        private static readonly Color CardSel = new Color(0.150f, 0.215f, 0.320f, 0.98f);
        private static readonly Color Border = new Color(0.21f, 0.31f, 0.45f, 0.78f);
        private static readonly Color Gold = new Color(0.94f, 0.75f, 0.36f, 1f);
        private static readonly Color Cyan = new Color(0.36f, 0.84f, 0.98f, 1f);
        private static readonly Color Emerald = new Color(0.38f, 0.86f, 0.58f, 1f);
        private static readonly Color Crimson = new Color(0.91f, 0.39f, 0.44f, 1f);
        private static readonly Color Ink = new Color(0.93f, 0.96f, 0.99f, 1f);
        private static readonly Color Muted = new Color(0.64f, 0.73f, 0.84f, 1f);
        private static readonly Color Dim = new Color(0.42f, 0.50f, 0.62f, 1f);

        private static readonly Color[] BranchColors =
        {
            new Color(0.95f, 0.72f, 0.32f, 1f),
            new Color(0.92f, 0.44f, 0.46f, 1f),
            new Color(0.36f, 0.82f, 0.98f, 1f),
            new Color(0.68f, 0.54f, 0.96f, 1f),
            new Color(0.38f, 0.86f, 0.58f, 1f)
        };

        private static readonly (float X, float Y, float Speed, float Size)[] Stars = BuildStars();

        private const float NodeW = 186f;
        private const float NodeH = 84f;
        private const float ColGap = 214f;
        private const float RowGap = 110f;

        private ISkillTreeSession subject;
        private string[] titles, costs;
        private Texture2D[] icons;
        private Vector2[] positions;
        private int[] branchRows;
        private string[] branchLabels;
        private (Vector2 Start, Vector2 End, StarPathRequirement Requirement, int Row)[] links;
        private (Vector2 Start, Vector2 End, string Group)[] exclusiveLinks;

        private StarPathNodeDef selected;
        private string title, description, upgrade;
        private int revision = -1;
        private Vector2 scroll, detailScroll;

        // Motion & transition timers
        private float elapsed;
        private float treeSwitchAge = 1f;
        private float selectAge = 1f;
        private float respecAge = 1f;
        private StarPathNodeDef burstNode;
        private float burstAge = 1f;

        public override Vector2 InitialSize => new Vector2(Math.Min(1210f, UI.screenWidth - 36f), Math.Min(770f, UI.screenHeight - 40f));
        protected override float Margin => 0f;

        public StarPathWindow(StarPathSubject subject) : this(new StarPathTreeSession(subject)) { }
        public StarPathWindow(AstralArts.AstralEntry entry) : this(new AstralTreeSession(entry)) { }

        private StarPathWindow(ISkillTreeSession session)
        {
            doWindowBackground = false;
            drawShadow = true;
            forcePause = true;
            absorbInputAroundWindow = true;
            preventCameraMotion = true;
            closeOnCancel = true;
            BindSession(session);
        }

        private static (float, float, float, float)[] BuildStars()
        {
            var pts = new (float, float, float, float)[56];
            int seed = 4242;
            for (int i = 0; i < pts.Length; i++)
            {
                seed = seed * 1103515245 + 12345;
                float x = ((seed >> 16) & 0x7fff) / 32768f;
                seed = seed * 1103515245 + 12345;
                float y = ((seed >> 16) & 0x7fff) / 32768f;
                pts[i] = (x, y, 0.003f + (i % 3) * 0.004f, 1.3f + (i % 3) * 0.6f);
            }
            return pts;
        }

        private void BindSession(ISkillTreeSession session)
        {
            subject = session ?? throw new ArgumentNullException(nameof(session));
            int count = subject.Tree.nodes.Count;
            titles = new string[count];
            costs = new string[count];
            icons = new Texture2D[count];
            positions = new Vector2[count];

            var rowMap = new SortedDictionary<int, string>();
            var indices = new Dictionary<StarPathNodeDef, int>();
            var byExclusive = new Dictionary<string, List<int>>(StringComparer.Ordinal);

            for (int i = 0; i < count; i++)
            {
                StarPathNodeDef node = subject.Tree.nodes[i];
                titles[i] = node.Title;
                icons[i] = subject.Icon(node);
                positions[i] = new Vector2(22f + node.column * ColGap, 24f + node.row * RowGap);
                indices[node] = i;
                if (!rowMap.ContainsKey(node.row))
                    rowMap[node.row] = !string.IsNullOrEmpty(node.branchKey) ? node.branchKey.Translate().RawText : node.Title;
                if (!string.IsNullOrEmpty(node.exclusiveGroup))
                {
                    if (!byExclusive.TryGetValue(node.exclusiveGroup, out List<int> list)) byExclusive[node.exclusiveGroup] = list = new List<int>();
                    list.Add(i);
                }
            }

            branchRows = new int[rowMap.Count];
            branchLabels = new string[rowMap.Count];
            int b = 0;
            foreach (var kv in rowMap) { branchRows[b] = kv.Key; branchLabels[b] = kv.Value; b++; }

            var conns = new List<(Vector2, Vector2, StarPathRequirement, int)>();
            for (int i = 0; i < count; i++)
            {
                StarPathNodeDef node = subject.Tree.nodes[i];
                foreach (StarPathRequirement req in node.requirements)
                {
                    int parent = indices[req.node];
                    Vector2 s = positions[parent] + new Vector2(NodeW, NodeH * 0.5f);
                    Vector2 e = positions[i] + new Vector2(0f, NodeH * 0.5f);
                    if (req.node.column == node.column)
                    {
                        s = positions[parent] + new Vector2(NodeW * 0.5f, node.row < req.node.row ? 0f : NodeH);
                        e = positions[i] + new Vector2(NodeW * 0.5f, node.row < req.node.row ? NodeH : 0f);
                    }
                    conns.Add((s, e, req, node.row));
                }
            }
            links = conns.ToArray();

            var exList = new List<(Vector2, Vector2, string)>();
            foreach (var kv in byExclusive)
            {
                if (kv.Value.Count < 2) continue;
                int a = kv.Value[0], c = kv.Value[1];
                exList.Add((positions[a] + new Vector2(NodeW, NodeH * 0.5f), positions[c] + new Vector2(0f, NodeH * 0.5f), kv.Key));
            }
            exclusiveLinks = exList.ToArray();

            selected = subject.Tree.nodes[0];
            scroll = Vector2.zero;
            detailScroll = Vector2.zero;
            treeSwitchAge = 0f;
            selectAge = 0f;
            Refresh();
        }

        public override void WindowUpdate()
        {
            base.WindowUpdate();
            float dt = Mathf.Min(0.05f, Time.unscaledDeltaTime);
            elapsed += dt;
            treeSwitchAge += dt;
            selectAge += dt;
            burstAge += dt;
            respecAge += dt;
        }

        private void Refresh()
        {
            revision = subject.Revision;
            title = subject.Title + " · " + subject.Pawn.LabelShortCap;
            for (int i = 0; i < costs.Length; i++)
            {
                StarPathNodeDef node = subject.Tree.nodes[i];
                int rank = subject.Account.Rank(node);
                costs[i] = rank == node.ranks.Count ? "Lihuat_StarPathMastered".Translate().ToString()
                    : "Lihuat_StarPathCost".Translate(node.ranks[rank].cost);
            }
            RefreshSelected();
        }

        private void RefreshSelected()
        {
            description = subject.Detail(selected);
            int rank = subject.Account.Rank(selected);
            upgrade = rank == selected.ranks.Count ? "Lihuat_StarPathMastered".Translate().ToString()
                : "Lihuat_StarPathUpgrade".Translate(selected.ranks[rank].cost);
        }

        public override void DoWindowContents(Rect rect)
        {
            if (revision != subject.Revision) Refresh();
            Color savedColor = GUI.color;
            GameFont savedFont = Text.Font;
            TextAnchor savedAnchor = Text.Anchor;
            try
            {
                float intro = EaseOutCubic(elapsed / 0.25f);
                Rect win = new Rect(rect.x, rect.y + (1f - intro) * 14f, rect.width, rect.height);
                GUI.color = new Color(1f, 1f, 1f, intro);

                DrawBackdrop(win);
                DrawTopBar(new Rect(win.x, win.y, win.width, 64f));
                DrawBranchBar(new Rect(win.x + 14f, win.y + 74f, win.width - 332f, 34f));

                float sw = EaseOutCubic(treeSwitchAge / 0.26f);
                Rect canvasFrame = new Rect(win.x + 14f, win.y + 116f, win.width - 332f, win.height - 130f);
                Rect canvasAnim = new Rect(canvasFrame.x + (1f - sw) * 20f, canvasFrame.y, canvasFrame.width, canvasFrame.height);
                GUI.color = new Color(1f, 1f, 1f, intro * sw);
                DrawTreeCanvas(canvasAnim);

                GUI.color = new Color(1f, 1f, 1f, intro);
                DrawSweep(canvasFrame, treeSwitchAge, subject.IsAstral ? Cyan : Gold);
                DrawSweep(canvasFrame, respecAge, Crimson);

                float selEase = EaseOutCubic(selectAge / 0.18f);
                Rect inspector = new Rect(canvasFrame.xMax + 14f + (1f - selEase) * 10f, win.y + 74f, 290f, win.height - 88f);
                GUI.color = new Color(1f, 1f, 1f, intro * (0.4f + 0.6f * selEase));
                DrawInspector(inspector);
            }
            finally
            {
                GUI.color = savedColor;
                Text.Font = savedFont;
                Text.Anchor = savedAnchor;
            }
        }

        private void DrawBackdrop(Rect r)
        {
            Fill(r, VoidBg);
            for (int i = 0; i < Stars.Length; i++)
            {
                var s = Stars[i];
                float dx = (s.X + elapsed * s.Speed) % 1f;
                float dy = (s.Y + elapsed * s.Speed * 0.25f) % 1f;
                float tw = 0.35f + 0.55f * Mathf.Sin(elapsed * (1.2f + (i % 4) * 0.5f) + i);
                Color col = (i % 6 == 0) ? Alpha(Gold, tw * 0.65f) : Alpha(Cyan, tw * 0.52f);
                Fill(new Rect(r.x + dx * r.width, r.y + dy * r.height, s.Size, s.Size), col);
            }
            Outline(r, Alpha(subject.IsAstral ? Cyan : Gold, 0.55f), 1.5f);
            CornerBrackets(r, 16f, 2f, Alpha(subject.IsAstral ? Cyan : Gold, 0.72f + 0.25f * Pulse(2.1f)));
        }

        private void DrawTopBar(Rect r)
        {
            Fill(r, Surface);
            Fill(new Rect(r.x, r.yMax - 1f, r.width, 1f), Border);

            Label(new Rect(r.x + 18f, r.y + 8f, 340f, 26f), title, Ink, GameFont.Medium);
            Label(new Rect(r.x + 18f, r.y + 36f, 440f, 20f), subject.Status, Muted, GameFont.Tiny);

            float rx = r.xMax - 46f;
            if (ActionBtn(new Rect(rx, r.y + 16f, 32f, 32f), "X", Crimson, true)) { Close(); return; }

            if (subject is ISkillTreeRelearn relearn)
            {
                rx -= 118f;
                string fail = relearn.RelearnFailure;
                Rect rb = new Rect(rx, r.y + 16f, 110f, 32f);
                if (ActionBtn(rb, "Lihuat_AstralRelearn".Translate(), Crimson, fail == null))
                    Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation("Lihuat_AstralRelearnConfirm".Translate(subject.Account.SpentPoints),
                        () => { if (relearn.Relearn()) { respecAge = 0f; Refresh(); } }));
                if (fail != null) TooltipHandler.TipRegion(rb, fail.Translate());
            }

            StarPathSubject otherSp = subject.IsAstral ? LihuatGame.Current?.StarPaths?.Find(subject.Pawn) : null;
            AstralArts.AstralEntry otherAa = !subject.IsAstral ? LihuatGame.Current?.AstralArts?.Find(subject.Pawn) : null;
            if (otherSp != null || otherAa != null)
            {
                rx -= 142f;
                string swLabel = otherSp != null ? "Lihuat_StarPathTitle".Translate() : "Lihuat_AstralSkillTitle".Translate();
                if (ActionBtn(new Rect(rx, r.y + 16f, 134f, 32f), swLabel, otherSp != null ? Gold : Cyan, true))
                {
                    BindSession(otherSp != null ? (ISkillTreeSession)new StarPathTreeSession(otherSp) : new AstralTreeSession(otherAa));
                    return;
                }
            }

            rx -= 126f;
            Color ptCol = subject.Account.AvailablePoints > 0 ? Gold : Dim;
            Pill(new Rect(rx, r.y + 16f, 118f, 32f), "Lihuat_StarPathPointsPill".Translate(subject.Account.AvailablePoints), ptCol);
        }

        private void DrawBranchBar(Rect r)
        {
            if (branchRows.Length == 0) return;
            float gap = 8f;
            float w = (r.width - gap * (branchRows.Length - 1)) / branchRows.Length;
            for (int i = 0; i < branchRows.Length; i++)
            {
                int row = branchRows[i];
                Color accent = BranchColors[row % BranchColors.Length];
                bool cur = selected.row == row;
                Rect btn = new Rect(r.x + i * (w + gap), r.y, w, r.height);
                bool over = Mouse.IsOver(btn);
                Fill(btn, cur ? Alpha(accent, 0.24f) : over ? CardHover : Surface);
                Outline(btn, cur ? accent : over ? Alpha(accent, 0.55f) : Border);
                if (cur) Fill(new Rect(btn.x, btn.yMax - 2.5f, btn.width, 2.5f), accent);
                Label(btn, branchLabels[i], cur ? Ink : Muted, GameFont.Small, TextAnchor.MiddleCenter);
                if (Widgets.ButtonInvisible(btn))
                {
                    for (int n = 0; n < subject.Tree.nodes.Count; n++)
                        if (subject.Tree.nodes[n].row == row) { SelectNode(n, true); break; }
                }
            }
        }

        private void SelectNode(int index, bool focus)
        {
            if (selected != subject.Tree.nodes[index]) selectAge = 0f;
            selected = subject.Tree.nodes[index];
            detailScroll = Vector2.zero;
            if (focus) scroll = new Vector2(scroll.x, Math.Max(0f, positions[index].y - 16f));
            RefreshSelected();
        }

        private void DrawTreeCanvas(Rect rect)
        {
            Fill(rect, Alpha(Surface, 0.90f));
            Outline(rect, Border);

            float maxW = 0f, maxH = 0f;
            foreach (Vector2 pos in positions) { maxW = Math.Max(maxW, pos.x + NodeW + 28f); maxH = Math.Max(maxH, pos.y + NodeH + 28f); }
            Rect view = new Rect(0f, 0f, Math.Max(rect.width - 18f, maxW), Math.Max(rect.height - 18f, maxH));

            Widgets.BeginScrollView(rect, ref scroll, view);
            try
            {
                for (int b = 0; b < branchRows.Length; b++)
                {
                    int row = branchRows[b];
                    Rect band = new Rect(8f, 12f + row * RowGap, view.width - 16f, NodeH + 22f);
                    Color c = BranchColors[row % BranchColors.Length];
                    Fill(band, Alpha(c, selected.row == row ? 0.085f : 0.04f));
                    Fill(new Rect(band.x, band.y, 3f, band.height), Alpha(c, selected.row == row ? 0.9f : 0.45f));
                }

                // Prerequisite links with animated flowing energy sparks!
                for (int li = 0; li < links.Length; li++)
                {
                    var link = links[li];
                    bool met = subject.Account.Rank(link.Requirement.node) >= link.Requirement.rank;
                    Color lineCol = met ? BranchColors[link.Row % BranchColors.Length] : Alpha(Border, 0.55f);
                    Widgets.DrawLine(link.Start, link.End, lineCol, met ? 2.6f : 1.5f);
                    if (met)
                    {
                        float phase = (elapsed * 0.65f + li * 0.23f) % 1f;
                        Vector2 spark = Vector2.Lerp(link.Start, link.End, phase);
                        Fill(new Rect(spark.x - 3f, spark.y - 3f, 6f, 6f), Ink);
                        Fill(new Rect(spark.x - 5f, spark.y - 5f, 10f, 10f), Alpha(lineCol, 0.42f));
                    }
                }

                // Mutually exclusive links with breathing crimson badge
                foreach (var ex in exclusiveLinks)
                {
                    float p = 0.55f + 0.45f * Pulse(3.0f);
                    Widgets.DrawLine(ex.Start, ex.End, Alpha(Crimson, 0.5f + 0.35f * p), 2f);
                    Vector2 mid = (ex.Start + ex.End) * 0.5f;
                    Pill(new Rect(mid.x - 16f, mid.y - 10f, 32f, 20f), "OR", Crimson);
                }

                for (int i = 0; i < subject.Tree.nodes.Count; i++)
                {
                    if (positions[i].y + NodeH >= scroll.y - 20f && positions[i].y <= scroll.y + rect.height + 20f)
                        DrawNode(i);
                }
            }
            finally { Widgets.EndScrollView(); }
        }

        private void DrawNode(int index)
        {
            StarPathNodeDef node = subject.Tree.nodes[index];
            Rect card = new Rect(positions[index].x, positions[index].y, NodeW, NodeH);
            int rank = subject.Account.Rank(node);
            bool mastered = rank >= node.ranks.Count;
            bool lockedEx = SkillTreeProgression.HasExclusiveConflict(subject.Account, subject.Tree, node);
            bool sel = selected == node;
            bool hover = Mouse.IsOver(card);
            bool canUp = subject.Failure(node) == null;
            Color accent = BranchColors[node.row % BranchColors.Length];

            Fill(card, lockedEx ? Alpha(VoidBg, 0.85f) : sel ? CardSel : hover ? CardHover : CardBg);

            float breathe = canUp ? 0.55f + 0.45f * Pulse(3.2f, index * 0.4f) : 1f;
            Color borderCol = sel ? Gold : lockedEx ? Alpha(Crimson, 0.55f) : mastered ? Emerald : rank > 0 ? accent : canUp ? Alpha(accent, 0.55f + 0.4f * breathe) : Border;
            Outline(card, borderCol, sel || node.keystone ? 2f : 1f);
            Fill(new Rect(card.x, card.y, 4f, card.height), lockedEx ? Crimson : rank > 0 ? accent : Alpha(accent, 0.35f));

            if (sel) CornerBrackets(card, 9f, 2f, Gold);
            else if (hover && !lockedEx) CornerBrackets(card, 7f, 1.5f, Alpha(accent, 0.8f));

            // Upgrade Celebration Burst Ring & Flash!
            if (node == burstNode && burstAge < 0.55f)
            {
                float t = EaseOutCubic(burstAge / 0.55f);
                float grow = t * 14f;
                Rect ring = new Rect(card.x - grow, card.y - grow, card.width + grow * 2f, card.height + grow * 2f);
                Outline(ring, Alpha(Gold, (1f - t) * 0.95f), 2.5f);
                Fill(card, Alpha(Gold, (1f - t) * 0.35f));
            }

            float textX = card.x + 12f;
            Texture2D icon = icons[index];
            if (icon != null)
            {
                Rect ic = new Rect(card.x + 10f, card.y + 12f, 36f, 36f);
                GUI.color = rank > 0 ? Color.white : new Color(0.65f, 0.70f, 0.78f, 0.85f);
                GUI.DrawTexture(ic, icon);
                GUI.color = Color.white;
                textX = ic.xMax + 8f;
            }

            Label(new Rect(textX, card.y + 8f, card.xMax - textX - 8f, 24f), titles[index],
                lockedEx ? Dim : sel || rank > 0 ? Ink : Muted, GameFont.Small);

            if (node.keystone)
                Label(new Rect(textX, card.y + 30f, card.xMax - textX - 8f, 18f),
                    lockedEx ? "Lihuat_StarPathExclusiveLockedShort".Translate() : "Lihuat_StarPathKeystoneTag".Translate(),
                    lockedEx ? Crimson : Gold, GameFont.Tiny);
            else if (icon != null)
                Label(new Rect(textX, card.y + 30f, card.xMax - textX - 8f, 18f), "Lihuat_AstralActiveSpellTag".Translate(), Cyan, GameFont.Tiny);

            float pipY = card.yMax - 20f;
            for (int p = 0; p < node.ranks.Count; p++)
            {
                Rect pip = new Rect(card.x + 12f + p * 16f, pipY, 12f, 8f);
                Fill(pip, p < rank ? accent : Alpha(Dim, 0.35f));
                Outline(pip, Alpha(accent, 0.6f));
            }

            Label(new Rect(card.x + 76f, card.yMax - 24f, card.width - 84f, 20f), costs[index],
                mastered ? Emerald : canUp ? Gold : Dim, GameFont.Tiny, TextAnchor.MiddleRight);

            if (Widgets.ButtonInvisible(card)) SelectNode(index, false);
        }

        private void DrawInspector(Rect rect)
        {
            Fill(rect, Surface);
            Outline(rect, Border);
            CornerBrackets(rect, 10f, 1.5f, Alpha(BranchColors[selected.row % BranchColors.Length], 0.65f));
            Rect inner = rect.ContractedBy(14f);
            Color accent = BranchColors[selected.row % BranchColors.Length];
            int rank = subject.Account.Rank(selected);

            float y = inner.y;
            Texture2D icon = subject.Icon(selected);
            if (icon != null)
            {
                GUI.DrawTexture(new Rect(inner.x, y, 36f, 36f), icon);
                Label(new Rect(inner.x + 44f, y + 4f, inner.width - 44f, 28f), selected.Title, Ink, GameFont.Medium);
                y += 44f;
            }
            else
            {
                Label(new Rect(inner.x, y, inner.width, 30f), selected.Title, Ink, GameFont.Medium);
                y += 34f;
            }

            string tag = selected.keystone ? "Lihuat_StarPathKeystoneTag".Translate().RawText
                : icon != null ? "Lihuat_AstralActiveSpellTag".Translate().RawText : "Lihuat_StarPathMasteryTag".Translate().RawText;
            Pill(new Rect(inner.x, y, 108f, 22f), tag, selected.keystone ? Gold : accent);
            Pill(new Rect(inner.x + 116f, y, 76f, 22f), $"{rank} / {selected.ranks.Count}", rank >= selected.ranks.Count ? Emerald : Cyan);
            y += 32f;

            Fill(new Rect(inner.x, y, inner.width, 1f), Border);
            y += 10f;

            Rect descOut = new Rect(inner.x, y, inner.width, inner.yMax - y - 92f);
            Rect descView = new Rect(0f, 0f, descOut.width - 16f, Math.Max(descOut.height, Text.CalcHeight(description, descOut.width - 16f) + 8f));
            Widgets.BeginScrollView(descOut, ref detailScroll, descView);
            try { Label(descView, description, Ink, GameFont.Small); }
            finally { Widgets.EndScrollView(); }

            string failure = subject.Failure(selected);
            if (failure != null)
                Label(new Rect(inner.x, inner.yMax - 82f, inner.width, 34f), failure.Translate(), Crimson, GameFont.Tiny);

            if (ActionBtn(new Rect(inner.x, inner.yMax - 42f, inner.width, 38f), upgrade,
                rank >= selected.ranks.Count ? Emerald : selected.keystone ? Gold : Cyan, failure == null))
            {
                if (subject.Upgrade(selected))
                {
                    burstNode = selected;
                    burstAge = 0f;
                    Refresh();
                }
            }
        }

        private float Pulse(float freq, float phase = 0f) => 0.5f + 0.5f * Mathf.Sin(elapsed * freq + phase);
        private static float EaseOutCubic(float t) { t = Mathf.Clamp01(t); return 1f - Mathf.Pow(1f - t, 3f); }
        private static Color Alpha(Color c, float a) => new Color(c.r, c.g, c.b, c.a * a);
        private static void Fill(Rect r, Color c) { Color p = GUI.color; GUI.color = c; GUI.DrawTexture(r, BaseContent.WhiteTex); GUI.color = p; }
        private static void Outline(Rect r, Color c, float t = 1f)
        {
            Fill(new Rect(r.x, r.y, r.width, t), c);
            Fill(new Rect(r.x, r.yMax - t, r.width, t), c);
            Fill(new Rect(r.x, r.y, t, r.height), c);
            Fill(new Rect(r.xMax - t, r.y, t, r.height), c);
        }
        private static void CornerBrackets(Rect r, float len, float thick, Color c)
        {
            Fill(new Rect(r.x, r.y, len, thick), c);
            Fill(new Rect(r.x, r.y, thick, len), c);
            Fill(new Rect(r.xMax - len, r.y, len, thick), c);
            Fill(new Rect(r.xMax - thick, r.y, thick, len), c);
            Fill(new Rect(r.x, r.yMax - thick, len, thick), c);
            Fill(new Rect(r.x, r.yMax - len, thick, len), c);
            Fill(new Rect(r.xMax - len, r.yMax - thick, len, thick), c);
            Fill(new Rect(r.xMax - thick, r.yMax - len, thick, len), c);
        }
        private static void DrawSweep(Rect r, float age, Color accent)
        {
            if (age < 0f || age > 0.36f) return;
            float t = age / 0.36f;
            float alpha = (1f - t) * 0.35f;
            float sw = r.width * 0.25f;
            float x = Mathf.Lerp(r.x - sw, r.xMax, EaseOutCubic(t));
            Rect bar = new Rect(Mathf.Max(r.x, x), r.y, Mathf.Max(0f, Mathf.Min(r.xMax, x + sw) - Mathf.Max(r.x, x)), 2.5f);
            Fill(bar, Alpha(accent, alpha * 2.2f));
            Fill(r, Alpha(accent, alpha * 0.14f));
        }
        private static void Label(Rect r, string text, Color color, GameFont font = GameFont.Small, TextAnchor anchor = TextAnchor.UpperLeft)
        {
            GameFont f = Text.Font; TextAnchor a = Text.Anchor; Color c = GUI.color;
            Text.Font = font; Text.Anchor = anchor; GUI.color = color;
            Widgets.Label(r, text ?? string.Empty);
            GUI.color = c; Text.Anchor = a; Text.Font = f;
        }
        private static void Pill(Rect r, string text, Color accent)
        {
            Fill(r, Alpha(accent, 0.16f)); Outline(r, Alpha(accent, 0.65f));
            Label(r, text, accent, GameFont.Tiny, TextAnchor.MiddleCenter);
        }
        private bool ActionBtn(Rect r, string text, Color accent, bool enabled)
        {
            bool over = enabled && Mouse.IsOver(r);
            float glow = over ? 0.06f * Pulse(5.0f) : 0f;
            Fill(r, !enabled ? Alpha(Surface, 0.65f) : over ? Alpha(accent, 0.30f + glow) : Alpha(accent, 0.16f));
            Outline(r, !enabled ? Alpha(Border, 0.45f) : over ? accent : Alpha(accent, 0.75f), over ? 1.5f : 1f);
            if (over) CornerBrackets(r, 6f, 1.5f, accent);
            Label(r, text, enabled ? Ink : Dim, GameFont.Small, TextAnchor.MiddleCenter);
            return enabled && Widgets.ButtonInvisible(r);
        }
    }
}
