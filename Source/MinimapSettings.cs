using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public enum MarkerKind { Colonist, Prisoner, ColonyAnimal, Wildlife, Predator, Hostile, Friendly, Fire, Bullet, Shell, DropPod }
    public enum MarkerShape { Dot, DotCentre, Ring, Diamond, Square, Triangle, Fuzzy }
    public enum MinimapMode { Free, CommsConsole }
    public enum PaletteSlot { Ground, Plants, Buildings, Water, Fog }

    public sealed class MarkerStyle : IExposable
    {
        public bool Show = true;
        public Color Color;
        public MarkerShape Shape;
        public void ExposeData()
        {
            Scribe_Values.Look(ref Show, "show", true);
            Scribe_Values.Look(ref Color, "color");
            Scribe_Values.Look(ref Shape, "shape");
        }
    }

    /// <summary>Every minimap option, saved with the mod settings.</summary>
    public static class MinimapSettings
    {
        internal const float MinSize = 140, MaxSize = 600, DefaultSize = 200;
        internal static readonly float[] Zooms = { 1f, 1.25f, 5f / 3, 2.5f, 5f, 8f };

        internal static readonly (string Label, Color Color, MarkerShape Shape, float Size, bool Show)[] MarkerDefaults =
        {
            ("Colonists", new Color(.3f, .95f, 1f), MarkerShape.Diamond, 7, true),
            ("Prisoners", new Color(1f, .9f, .2f), MarkerShape.Dot, 5, true),
            ("Colony animals", new Color(.35f, 1f, .35f), MarkerShape.Dot, 4, true),
            ("Wildlife", new Color(.75f, .95f, 1f), MarkerShape.Dot, 3, false),
            ("Predators", new Color(1f, .55f, .15f), MarkerShape.Triangle, 5, true),
            ("Hostiles", new Color(1f, .22f, .2f), MarkerShape.Dot, 5, true),
            ("Friendlies", new Color(.3f, .45f, 1f), MarkerShape.Dot, 5, true),
            ("Fires", new Color(1f, .5f, .1f), MarkerShape.Diamond, 5, true),
            ("Small arms fire", new Color(1f, .95f, .6f), MarkerShape.Dot, 2, true),
            ("Overhead projectiles (mortars)", new Color(1f, .4f, .3f), MarkerShape.Ring, 6, true),
            ("Drop pods", new Color(.6f, .85f, 1f), MarkerShape.Square, 6, true),
        };
        static readonly Color[] PaletteDefaults =
        {
            new Color32(109, 76, 48, 255), new Color32(68, 78, 36, 255), new Color32(224, 213, 186, 255),
            new Color32(65, 116, 147, 255), new Color32(19, 21, 23, 255),
        };

        public static MinimapMode Mode;
        public static bool Docked = true, ShowButton = true, Coordinates = true, DrawPlants = true, FactionColours, AttackAlerts = true, Glow = true;
        public static bool RealTerrain = true, RealBuildings, RealPlants;
        public static float Size = DefaultSize, FloatX = -1, FloatY = -1, IconScale = 1, ColonistScale = 1;
        public static int ZoomIndex, PingButton;
        public static MarkerStyle[] Styles = DefaultStyles();
        public static Color[] Palette = (Color[])PaletteDefaults.Clone();

        public static MarkerStyle Style(MarkerKind kind) => Styles[(int)kind];
        public static float MarkerSize(MarkerKind kind) =>
            MarkerDefaults[(int)kind].Size * (kind == MarkerKind.Colonist ? ColonistScale : IconScale);
        public static Color Colour(PaletteSlot slot) => Palette[(int)slot];

        static MarkerStyle[] DefaultStyles() => MarkerDefaults
            .Select(d => new MarkerStyle { Show = d.Show, Color = d.Color, Shape = d.Shape }).ToArray();

        public static void Reset()
        {
            Mode = MinimapMode.Free; Docked = ShowButton = Coordinates = DrawPlants = AttackAlerts = RealTerrain = Glow = true;
            FactionColours = RealBuildings = RealPlants = false;
            Size = DefaultSize; FloatX = FloatY = -1; IconScale = ColonistScale = 1; ZoomIndex = PingButton = 0;
            Styles = DefaultStyles(); Palette = (Color[])PaletteDefaults.Clone();
            Minimap.Invalidate();
        }

        public static void ExposeData()
        {
            Scribe_Values.Look(ref Mode, "minimapMode");
            Scribe_Values.Look(ref Docked, "minimapDocked", true);
            Scribe_Values.Look(ref ShowButton, "minimapShowButton", true);
            Scribe_Values.Look(ref Coordinates, "minimapCoordinates", true);
            Scribe_Values.Look(ref Glow, "minimapGlow", true);
            Scribe_Values.Look(ref DrawPlants, "minimapPlants", true);
            Scribe_Values.Look(ref FactionColours, "minimapFactionColours");
            Scribe_Values.Look(ref AttackAlerts, "minimapAttackAlerts", true);
            Scribe_Values.Look(ref RealTerrain, "minimapRealTerrain", true);
            Scribe_Values.Look(ref RealBuildings, "minimapRealBuildings");
            Scribe_Values.Look(ref RealPlants, "minimapRealPlants");
            Scribe_Values.Look(ref Size, "minimapSize", DefaultSize);
            Scribe_Values.Look(ref FloatX, "minimapX", -1);
            Scribe_Values.Look(ref FloatY, "minimapY", -1);
            Scribe_Values.Look(ref IconScale, "minimapIconScale", 1);
            Scribe_Values.Look(ref ColonistScale, "minimapColonistScale", 1);
            Scribe_Values.Look(ref ZoomIndex, "minimapZoom");
            Scribe_Values.Look(ref PingButton, "minimapPingButton");
            var styles = Styles.ToList();
            Scribe_Collections.Look(ref styles, "minimapMarkers", LookMode.Deep);
            var palette = Palette.ToList();
            Scribe_Collections.Look(ref palette, "minimapPalette", LookMode.Value);
            if (Scribe.mode != LoadSaveMode.LoadingVars) return;
            // Older settings files lack these lists; newer marker kinds keep their defaults.
            Styles = DefaultStyles();
            for (int i = 0; styles != null && i < styles.Count && i < Styles.Length; i++)
                if (styles[i] != null) Styles[i] = styles[i];
            Palette = (Color[])PaletteDefaults.Clone();
            for (int i = 0; palette != null && i < palette.Count && i < Palette.Length; i++) Palette[i] = palette[i];
            Size = Mathf.Clamp(Size, MinSize, MaxSize);
            ZoomIndex = Math.Clamp(ZoomIndex, 0, Zooms.Length - 1);
            IconScale = Mathf.Clamp(IconScale, .5f, 3); ColonistScale = Mathf.Clamp(ColonistScale, .5f, 3);
        }

        /// <summary>Mouse buttons the ping tool can use: none, middle, and the two side buttons.</summary>
        internal static readonly (int Button, string Label)[] PingButtons = { (0, "None"), (2, "Middle mouse"), (3, "Mouse 4"), (4, "Mouse 5") };
        internal static string PingButtonLabel => PingButtons.FirstOrDefault(b => b.Button == PingButton).Label ?? "None";
    }

    /// <summary>The minimap settings list, shared by the panel beside the minimap and the mod settings dialog.</summary>
    public static class MinimapSettingsUI
    {
        static List<Color> swatches;

        static List<Color> Swatches()
        {
            if (swatches != null) return swatches;
            swatches = new List<Color>();
            for (int v = 0; v < 4; v++)
                for (int h = 0; h < 18; h++)
                    swatches.Add(Color.HSVToRGB(h / 18f, new[] { .35f, .6f, .85f, 1f }[v], new[] { 1f, .9f, .7f, .45f }[v]));
            for (int g = 0; g < 18; g++) swatches.Add(Color.Lerp(Color.black, Color.white, g / 17f));
            swatches.AddRange(MinimapSettings.MarkerDefaults.Select(d => d.Color));
            return swatches;
        }

        static void Swatch(Rect rect, string header, Color current, Action<Color> apply)
        {
            Widgets.DrawBoxSolidWithOutline(rect, current, new Color(1, 1, 1, .35f));
            if (Widgets.ButtonInvisible(rect))
                Find.WindowStack.Add(new Dialog_ChooseColor(header, current, Swatches(), c => { apply(c); Minimap.Invalidate(); }));
        }

        static void Check(Listing_Standard list, string label, ref bool value, string tip = null)
        {
            bool before = value;
            list.CheckboxLabeled(label, ref value, tip);
            if (before != value) Minimap.Invalidate();
        }

        static void Header(Listing_Standard list, string label)
        {
            list.Gap(4);
            GUI.color = new Color(1, 1, 1, .6f);
            list.Label(label);
            GUI.color = Color.white;
            list.GapLine(4);
        }

        static float Slider(Listing_Standard list, string label, float value, float min, float max, float step)
        {
            var row = list.GetRect(24);
            Widgets.Label(row.LeftPart(.45f), label);
            float next = Widgets.HorizontalSlider(row.RightPart(.53f), value, min, max, true, roundTo: step);
            list.Gap(2);
            return next;
        }

        internal static string ShapeLabel(MarkerShape shape) => shape switch
        {
            MarkerShape.DotCentre => "Dot with centre",
            MarkerShape.Fuzzy => "Fuzzy",
            _ => shape.ToString(),
        };

        public static void Draw(Rect outer, ref Vector2 scroll, ref float height)
        {
            var view = new Rect(0, 0, outer.width - 16, height);
            Widgets.BeginScrollView(outer, ref scroll, view);
            var list = new Listing_Standard(); list.Begin(view);
            Text.Font = GameFont.Small;

            var pingRow = list.GetRect(26);
            Widgets.Label(pingRow.LeftHalf(), "Ping button");
            if (Widgets.ButtonText(pingRow.RightHalf(), MinimapSettings.PingButtonLabel))
                Find.WindowStack.Add(new FloatMenu(MinimapSettings.PingButtons
                    .Select(b => new FloatMenuOption(b.Label, () => MinimapSettings.PingButton = b.Button)).ToList()));
            GUI.color = new Color(1, 1, 1, .6f);
            Text.Font = GameFont.Tiny; list.Label("Set the ping keybind in Options > Controls."); Text.Font = GameFont.Small;
            GUI.color = Color.white;

            Header(list, "Minimap mode");
            if (list.RadioButton("Free", MinimapSettings.Mode == MinimapMode.Free, tooltip: "The minimap is always available."))
                MinimapSettings.Mode = MinimapMode.Free;
            if (list.RadioButton("Comms console", MinimapSettings.Mode == MinimapMode.CommsConsole,
                tooltip: "The minimap needs a powered comms console in the current window. Without one it shows no signal."))
                MinimapSettings.Mode = MinimapMode.CommsConsole;

            Header(list, "Map");
            Check(list, "Attack alerts", ref MinimapSettings.AttackAlerts, "Ping the minimap where an enemy damages your pawns or buildings, and pulse active threats.");
            Check(list, "Faction colours", ref MinimapSettings.FactionColours, "Colour hostile and friendly pawns by their faction.");
            Check(list, "Glowing markers", ref MinimapSettings.Glow, "Draw a soft glow under every marker.");
            Check(list, "Draw plants", ref MinimapSettings.DrawPlants);
            Check(list, "Real terrain colour", ref MinimapSettings.RealTerrain, "Colour each terrain like its texture. Off: use the ground and water colours below.");
            Check(list, "Real building colour", ref MinimapSettings.RealBuildings, "Colour buildings by what they are made of. Off: use the building colour below.");
            Check(list, "Real plant colour", ref MinimapSettings.RealPlants, "Colour plants like their textures. Off: use the plant colour below.");
            list.CheckboxLabeled("Coordinates", ref MinimapSettings.Coordinates, "Show the cell under the cursor below the minimap.");
            list.CheckboxLabeled("Show minimap button", ref MinimapSettings.ShowButton, "Show the minimap toggle in the play-settings buttons at the bottom right.");

            Header(list, "Colours");
            foreach (PaletteSlot slot in Enum.GetValues(typeof(PaletteSlot)))
            {
                var row = list.GetRect(22);
                Widgets.Label(row, slot.ToString());
                int i = (int)slot;
                Swatch(new Rect(row.xMax - 44, row.y + 3, 44, 16), slot + " colour", MinimapSettings.Palette[i], c => MinimapSettings.Palette[i] = c);
            }

            Header(list, "Markers");
            for (int k = 0; k < MinimapSettings.Styles.Length; k++)
            {
                var style = MinimapSettings.Styles[k];
                var label = MinimapSettings.MarkerDefaults[k].Label;
                var row = list.GetRect(24);
                Widgets.Checkbox(row.x, row.y, ref style.Show, 22);
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(new Rect(row.x + 28, row.y, row.width - 28 - 76, row.height), label);
                Text.Anchor = TextAnchor.UpperLeft;
                var shape = new Rect(row.xMax - 72, row.y + 1, 22, 22);
                if (style.Shape == MarkerShape.Fuzzy || MinimapSettings.Glow)
                {
                    GUI.color = new Color(style.Color.r, style.Color.g, style.Color.b, style.Shape == MarkerShape.Fuzzy ? .9f : .45f);
                    GUI.DrawTexture(shape.ExpandedBy(4), MinimapIcons.Glow);
                    GUI.color = Color.white;
                }
                if (style.Shape != MarkerShape.Fuzzy) MinimapMarkers.DrawShape(shape, style.Shape, style.Color, 12);
                TooltipHandler.TipRegion(shape, ShapeLabel(style.Shape) + ". Click to change.");
                if (Widgets.ButtonInvisible(shape))
                    Find.WindowStack.Add(new FloatMenu(Enum.GetValues(typeof(MarkerShape)).Cast<MarkerShape>()
                        .Select(s => new FloatMenuOption(ShapeLabel(s), () => style.Shape = s)).ToList()));
                Swatch(new Rect(row.xMax - 44, row.y + 4, 44, 16), label + " colour", style.Color, c => style.Color = c);
            }

            Header(list, "Size");
            MinimapSettings.Size = Mathf.Round(Slider(list, "Map size", MinimapSettings.Size, MinimapSettings.MinSize, MinimapSettings.MaxSize, 1));
            MinimapSettings.IconScale = Slider(list, "Icon scale", MinimapSettings.IconScale, .5f, 3, .05f);
            MinimapSettings.ColonistScale = Slider(list, "Colonist scale", MinimapSettings.ColonistScale, .5f, 3, .05f);
            list.Gap();
            if (!MinimapSettings.Docked && list.ButtonText("Dock to the top-right corner")) MinimapSettings.Docked = true;
            if (list.ButtonText("Reset minimap settings")) MinimapSettings.Reset();
            height = list.CurHeight + 12;
            list.End();
            Widgets.EndScrollView();
        }
    }

    /// <summary>The minimap settings from the Open World mod settings page.</summary>
    public sealed class Dialog_MinimapSettings : Verse.Window
    {
        Vector2 scroll;
        float height = 1200;

        public Dialog_MinimapSettings()
        {
            doCloseX = true; doCloseButton = true; closeOnClickedOutside = true; absorbInputAroundWindow = true;
        }
        public override Vector2 InitialSize => new(420, Mathf.Min(820, UI.screenHeight - 40));

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 34), "Minimap settings");
            Text.Font = GameFont.Small;
            MinimapSettingsUI.Draw(new Rect(inRect.x, inRect.y + 40, inRect.width, inRect.height - 40 - CloseButSize.y - 10), ref scroll, ref height);
        }

        public override void PreClose()
        {
            base.PreClose();
            LoadedModManager.GetMod<OpenWorldMod>().WriteSettings();
        }
    }
}
