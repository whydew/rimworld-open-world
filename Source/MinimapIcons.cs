using System;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>Small white header icons, drawn from signed distance functions so they stay crisp and need no texture files.</summary>
    [StaticConstructorOnStartup]
    public static class MinimapIcons
    {
        public static readonly Texture2D Power = Make(Power_), Anchor = Make(Anchor_), Search = Make(Search_), Gear = Make(Gear_),
            Ping = Make(Ping_), Follow = Make(Follow_), Next = Make(Next_), Return = Make(Return_), Globe = Make(Globe_), Glow = MakeGlow();

        const int Size = 32;

        static Texture2D Make(Func<Vector2, float> distance)
        {
            var tex = new Texture2D(Size, Size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    // Icon space: 0 at the centre, y up, about ±13 across.
                    var p = new Vector2(x + .5f - Size / 2f, y + .5f - Size / 2f);
                    tex.SetPixel(x, y, new Color(1, 1, 1, Mathf.Clamp01(.5f - distance(p))));
                }
            tex.Apply(false, true);
            return tex;
        }

        static Texture2D MakeGlow()
        {
            var tex = new Texture2D(Size, Size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    float d = new Vector2(x + .5f - Size / 2f, y + .5f - Size / 2f).magnitude / (Size / 2f);
                    tex.SetPixel(x, y, new Color(1, 1, 1, Mathf.Exp(-d * d * 5) * Mathf.Clamp01(1 - d)));
                }
            tex.Apply(false, true);
            return tex;
        }

        static float Ring(Vector2 p, Vector2 c, float r, float t) => Mathf.Abs((p - c).magnitude - r) - t;
        static float Disc(Vector2 p, Vector2 c, float r) => (p - c).magnitude - r;
        static float Segment(Vector2 p, Vector2 a, Vector2 b, float t)
        {
            var ab = b - a;
            float h = Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return (p - a - ab * h).magnitude - t;
        }
        static float Union(float a, float b) => Mathf.Min(a, b);
        static float Cut(float a, float b) => Mathf.Max(a, -b);

        static float Power_(Vector2 p)
        {
            float ring = Ring(p, Vector2.zero, 9, 1.6f);
            // Open the ring at the top for the stem.
            float gap = Mathf.Abs(p.x) - 4.5f;
            if (p.y > 0) ring = Mathf.Max(ring, -gap);
            return Union(ring, Segment(p, new Vector2(0, 1), new Vector2(0, 12), 1.7f));
        }

        static float Anchor_(Vector2 p)
        {
            float d = Segment(p, new Vector2(0, 8), new Vector2(0, -11), 1.5f);
            d = Union(d, Segment(p, new Vector2(-6, 4), new Vector2(6, 4), 1.4f));
            d = Union(d, Ring(p, new Vector2(0, 10.5f), 2.5f, 1.3f));
            float arc = Ring(p, new Vector2(0, -1), 10, 1.5f);
            if (p.y > -3) arc = Mathf.Max(arc, p.y + 3);
            d = Union(d, arc);
            d = Union(d, Segment(p, new Vector2(-10, -4), new Vector2(-12, 0), 1.4f));
            return Union(d, Segment(p, new Vector2(10, -4), new Vector2(12, 0), 1.4f));
        }

        static float Search_(Vector2 p) => Union(Ring(p, new Vector2(-3, 3), 7, 1.7f), Segment(p, new Vector2(2.5f, -2.5f), new Vector2(10, -10), 2.3f));

        static float Gear_(Vector2 p)
        {
            float angle = Mathf.Atan2(p.y, p.x);
            float teeth = Mathf.Cos(angle * 8) > .2f ? 12.5f : 9.5f;
            float outer = p.magnitude - teeth;
            return Cut(Union(outer, Disc(p, Vector2.zero, 9.5f)), Disc(p, Vector2.zero, 4.2f));
        }

        static float Ping_(Vector2 p)
        {
            var head = new Vector2(0, 4);
            float body = Disc(p, head, 7.5f);
            // A tapering tail to the point at the bottom.
            float tail = Mathf.Max(Mathf.Abs(p.x) - (p.y + 12) * .42f, Mathf.Max(-(p.y + 12), p.y - 4));
            return Cut(Union(body, tail), Disc(p, head, 3));
        }

        static float Follow_(Vector2 p)
        {
            float eye = Mathf.Max(Disc(p, new Vector2(0, -8), 14), Disc(p, new Vector2(0, 8), 14));
            float outline = Mathf.Max(eye, -(eye + 2.4f));
            return Union(outline, Disc(p, Vector2.zero, 3.8f));
        }

        static float Next_(Vector2 p)
        {
            // A right-pointing triangle and a bar: skip to the next colonist.
            float tri = Mathf.Max(-(p.x + 8), Mathf.Abs(p.y) * 1.1f + p.x * .9f - 4);
            return Union(tri, Segment(p, new Vector2(8.5f, -9), new Vector2(8.5f, 9), 1.8f));
        }

        static float Globe_(Vector2 p)
        {
            // An outline, an equator and one meridian squashed into an ellipse.
            float d = Union(Ring(p, Vector2.zero, 11, 1.5f), Segment(p, new Vector2(-11, 0), new Vector2(11, 0), 1.3f));
            return Union(d, Ring(new Vector2(p.x * 2.2f, p.y), Vector2.zero, 11, 2.4f));
        }

        static float Return_(Vector2 p)
        {
            // A back arrow: return the camera to the anchor.
            float d = Segment(p, new Vector2(-9, 0), new Vector2(9, 0), 1.6f);
            d = Union(d, Segment(p, new Vector2(-9, 0), new Vector2(-2.5f, 6.5f), 1.6f));
            return Union(d, Segment(p, new Vector2(-9, 0), new Vector2(-2.5f, -6.5f), 1.6f));
        }
    }
}
