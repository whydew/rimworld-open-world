using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace OpenWorld
{
    /// <summary>One minimap marker at a local map position (x, z), with fractions for moving projectiles.</summary>
    public readonly record struct Marker(Vector2 At, MarkerKind Kind, Color Color, bool Pulse, bool Selected);

    /// <summary>Collects and draws minimap markers: pawns, fires, projectiles, drop pods and finder hits.</summary>
    [StaticConstructorOnStartup]
    public static class MinimapMarkers
    {
        internal const int FinderCap = 2000;
        internal static readonly List<Marker> Markers = new(), Projectiles = new();
        internal static readonly List<Vector2> Found = new();
        internal static ThingDef FinderDef;
        static readonly Texture2D[] shapes = new Texture2D[Enum.GetValues(typeof(MarkerShape)).Length];
        static readonly Texture2D[] outlines = new Texture2D[shapes.Length];
        static readonly Color Outline = new(.09f, .08f, .07f);

        static Vector2 At(IntVec3 c) => new(c.x + .5f, c.z + .5f);

        internal static int Count(MarkerKind kind) => Markers.FindAll(m => m.Kind == kind).Count + Projectiles.FindAll(m => m.Kind == kind).Count;
        internal static int ThreatMarkers => Markers.FindAll(m => m.Kind == MarkerKind.Hostile && m.Pulse).Count;

        /// <summary>Which marker a pawn gets, or null when it stays off the minimap.</summary>
        internal static MarkerKind? Classify(Pawn p, Map map)
        {
            if (p.IsHiddenFromPlayer()) return null;
            if (p.IsColonist || p.IsColonyMech) return MarkerKind.Colonist;
            if (p.Position.Fogged(map)) return null;
            if (p.IsPrisonerOfColony) return MarkerKind.Prisoner;
            if (p.HostileTo(Faction.OfPlayer)) return MarkerKind.Hostile;
            if (p.RaceProps.Animal)
            {
                if (p.Faction == Faction.OfPlayer) return MarkerKind.ColonyAnimal;
                if (p.Faction == null) return p.RaceProps.predator ? MarkerKind.Predator : MarkerKind.Wildlife;
            }
            return MarkerKind.Friendly;
        }

        internal static void Collect(Map map)
        {
            Markers.Clear(); Found.Clear();
            var pawns = map.mapPawns.AllPawnsSpawned;
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (Classify(p, map) is not MarkerKind kind || !MinimapSettings.Style(kind).Show) continue;
                var color = MinimapSettings.Style(kind).Color;
                if (MinimapSettings.FactionColours && (kind == MarkerKind.Hostile || kind == MarkerKind.Friendly) && p.Faction != null)
                    color = p.Faction.Color;
                bool pulse = kind == MarkerKind.Colonist ? p.Downed
                    : kind == MarkerKind.Hostile && MinimapSettings.AttackAlerts && GenHostility.IsActiveThreatTo(p, Faction.OfPlayer);
                Markers.Add(new Marker(At(p.Position), kind, color, pulse, Find.Selector.IsSelected(p)));
            }
            Add(map, map.listerThings.ThingsInGroup(ThingRequestGroup.Fire), MarkerKind.Fire);
            Add(map, map.listerThings.ThingsOfDef(ThingDefOf.DropPodIncoming), MarkerKind.DropPod);
            Add(map, map.listerThings.ThingsInGroup(ThingRequestGroup.ActiveTransporter), MarkerKind.DropPod);
            if (FinderDef != null)
                foreach (var thing in map.listerThings.ThingsOfDef(FinderDef))
                {
                    if (Found.Count >= FinderCap) break;
                    if (thing.Spawned && !thing.Position.Fogged(map)) Found.Add(At(thing.Position));
                }
        }

        static void Add(Map map, List<Thing> things, MarkerKind kind)
        {
            var style = MinimapSettings.Style(kind);
            if (!style.Show) return;
            foreach (var thing in things)
                if (thing.Spawned && !thing.Position.Fogged(map)) Markers.Add(new Marker(At(thing.Position), kind, style.Color, false, false));
        }

        /// <summary>Projectiles move every tick, so they are read each repaint at their exact position.</summary>
        internal static void CollectProjectiles(Map map)
        {
            Projectiles.Clear();
            var bullets = MinimapSettings.Style(MarkerKind.Bullet); var shells = MinimapSettings.Style(MarkerKind.Shell);
            if (!bullets.Show && !shells.Show) return;
            foreach (var thing in map.listerThings.ThingsInGroup(ThingRequestGroup.Projectile))
            {
                if (thing is not Projectile projectile) continue;
                bool overhead = projectile.def.projectile?.flyOverhead == true;
                var style = overhead ? shells : bullets;
                if (!style.Show) continue;
                var pos = projectile.ExactPosition;
                Projectiles.Add(new Marker(new Vector2(pos.x, pos.z), overhead ? MarkerKind.Shell : MarkerKind.Bullet, style.Color, false, false));
            }
        }

        /// <summary>Marks every thing like the selected one, or clears the marks.</summary>
        internal static void ToggleFinder(Map map)
        {
            if (FinderDef != null) { FinderDef = null; Found.Clear(); return; }
            var thing = Find.Selector.SingleSelectedThing;
            if (thing == null)
            {
                Messages.Message("Select something first, then click the finder to mark every one like it.", MessageTypeDefOf.RejectInput, false);
                return;
            }
            FinderDef = thing.def;
            Collect(map);
            Messages.Message($"Marked {Found.Count} {FinderDef.label} on the minimap.", MessageTypeDefOf.SilentInput, false);
        }

        internal static Texture2D ShapeTexture(MarkerShape shape, bool outline)
        {
            var cache = outline ? outlines : shapes;
            return cache[(int)shape] ??= MakeShape(shape, outline);
        }

        /// <summary>Antialiased white shapes, tinted when drawn. Outline textures are the same shape grown by a ring.</summary>
        static Texture2D MakeShape(MarkerShape shape, bool outline)
        {
            const int size = 32;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            float grow = outline ? 3f : 0f, r = size / 2f - 4 + grow;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float px = x + .5f - size / 2f, py = y + .5f - size / 2f;
                    float d = shape switch
                    {
                        MarkerShape.Dot or MarkerShape.DotCentre => new Vector2(px, py).magnitude - r,
                        MarkerShape.Ring => outline ? new Vector2(px, py).magnitude - r : Mathf.Abs(new Vector2(px, py).magnitude - (r - 3)) - 3,
                        MarkerShape.Diamond => (Mathf.Abs(px) + Mathf.Abs(py)) / 1.25f - r,
                        MarkerShape.Square => Mathf.Max(Mathf.Abs(px), Mathf.Abs(py)) - r * .85f,
                        _ => Mathf.Max(-py - r * .7f, (py * .5f + Mathf.Abs(px) * .866f) - r * .55f),
                    };
                    float a = Mathf.Clamp01(.5f - d);
                    var c = new Color(1, 1, 1, a);
                    if (!outline && shape == MarkerShape.DotCentre && new Vector2(px, py).magnitude < r * .38f) c = new Color(.15f, .15f, .15f, a);
                    tex.SetPixel(x, y, c);
                }
            tex.Apply(false, true);
            return tex;
        }

        internal static void DrawShape(Rect rect, MarkerShape shape, Color color, float size)
        {
            var saved = GUI.color;
            var c = rect.center; float o = size * 32f / 24f;
            GUI.color = Outline;
            GUI.DrawTexture(new Rect(c.x - o / 2, c.y - o / 2, o, o), ShapeTexture(shape, true));
            GUI.color = color;
            GUI.DrawTexture(new Rect(c.x - o / 2, c.y - o / 2, o, o), ShapeTexture(shape, false));
            GUI.color = saved;
        }
    }

    public enum PingKind { Player, Attack }

    /// <summary>
    /// Pings on the map and minimap. Every ping enters through <see cref="Add"/>, whose arguments are plain values,
    /// so a multiplayer mod can sync that single method.
    /// </summary>
    public static class MinimapPings
    {
        public const float Seconds = 4f;
        public readonly record struct Ping(int MapId, IntVec3 Global, PingKind Kind, string Sender, float Start);
        internal static readonly List<Ping> Active = new();

        public static void Add(int mapId, int globalX, int globalZ, PingKind kind, string sender)
        {
            float now = Time.realtimeSinceStartup;
            var global = new IntVec3(globalX, 0, globalZ);
            // One attack ping per spot every two seconds keeps a long fight readable.
            if (kind == PingKind.Attack && Active.Exists(p => p.Kind == PingKind.Attack && p.MapId == mapId
                && now - p.Start < 2 && (p.Global - global).LengthHorizontalSquared < 64)) return;
            Active.Add(new Ping(mapId, global, kind, sender, now));
            if (kind == PingKind.Player) SoundDefOf.TinyBell.PlayOneShotOnCamera();
        }

        public static void PingLocal(Window w, IntVec3 local, PingKind kind)
        {
            var global = w.GlobalCell(local);
            // A player's ping goes to every player in multiplayer; an attack alert is already raised on each peer.
            if (kind == PingKind.Player) MpSync.Ping(w.map.uniqueID, global.x, global.z, Mp.Active ? Multiplayer.API.MP.PlayerName : Faction.OfPlayer.Name);
            else Add(w.map.uniqueID, global.x, global.z, kind, null);
        }

        internal static void Expire()
        {
            float now = Time.realtimeSinceStartup;
            Active.RemoveAll(p => now - p.Start > Seconds);
        }

        [HarmonyPatch(typeof(Thing), nameof(Thing.TakeDamage))]
        static class AttackAlert
        {
            static void Postfix(Thing __instance, DamageInfo dinfo)
            {
                if (!MinimapSettings.AttackAlerts || __instance.Faction != Faction.OfPlayer || !__instance.Spawned) return;
                var instigator = dinfo.Instigator;
                if (instigator == null || !instigator.HostileTo(Faction.OfPlayer)) return;
                var w = __instance.Map.GetComponent<Window>();
                if (w == null || !w.Initialized) return;
                PingLocal(w, __instance.Position, PingKind.Attack);
            }
        }
    }
}
