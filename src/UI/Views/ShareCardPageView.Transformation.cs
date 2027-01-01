using System.Drawing.Drawing2D;

namespace Tokra.UI.Views;

public sealed partial class ShareCardPageView
{
    // A single short pulse behind the existing artwork. Time is shared with
    // playback, so pausing freezes the pulse and changing tabs releases it.
    private void PaintTransformation(Graphics g, RectangleF art, float t)
    {
        if (t is < 0 or >= 1 || art.Width < 1 || art.Height < 1) return;
        var state = g.Save();
        try
        {
            g.SetClip(_stageBounds, CombineMode.Intersect);
            g.TranslateTransform(art.Left, art.Top);
            g.ScaleTransform(art.Width / 408, art.Height / 552);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            var color = ShareCardLevel.Accent(_character);
            var bright = LerpColor(color, Color.White, .78f);
            float ease = 1f - MathF.Pow(1f - t, 3f);
            float pulse = MathF.Min(1f, t * 9f) * MathF.Pow(1f - t, 1.35f);
            Color Tint(Color c, int alpha) => Color.FromArgb((int)(alpha * pulse), c);
            const float cx = 193f, cy = 305f;

            // Expanding light around the torso and a thin shockwave at the feet.
            PaintRadialOrb(g, cx, cy, 125 + 64 * ease, 182 + 63 * ease, Tint(color, 235));
            float radius = 56 + 125 * ease;
            float ry = radius * 1.21f;
            var ring = new RectangleF(cx - radius, cy - ry, 2 * radius, 2 * ry);
            using var bloom = new Pen(Tint(color, 115), 15 * (1 - t) + 1);
            using var edge = new Pen(Tint(bright, 250), 3.6f * (1 - t) + .6f);
            using var fine = new Pen(Tint(bright, 185), 1.3f);
            for (int side = 0; side < 2; side++)
            {
                float angle = 180 * side - 80 + 52 * ease;
                g.DrawArc(bloom, ring, angle, 108);
                g.DrawArc(edge, ring, angle, 102);
                g.DrawArc(fine, RectangleF.Inflate(ring, 6, 8), angle + 19, 53);
            }
            g.DrawEllipse(edge, cx - radius, 507 - ease * 16, 2 * radius, 36 * ease);
            g.DrawEllipse(fine, cx - radius * .81f, 514 - ease * 14, 1.62f * radius, 25 * ease);

            // Deterministic tapered rays accelerate outwards and dissipate.
            // No random per-frame jumps, full-screen flash or changes to the loop.
            using var ray = new SolidBrush(Tint(color, 220));
            using var core = new SolidBrush(Tint(bright, 251));
            PointF[] triangle = new PointF[3];
            for (int i = 0; i < 24; i++)
            {
                float a = MathF.Tau * i / 24 + .06f * MathF.Sin(i * 13);
                float dx = MathF.Cos(a), dy = MathF.Sin(a);
                float len = (i * 17 % 13) / 13f;
                float r1 = 38 + ease * (90 + len * 38);
                float r2 = Math.Min(188, r1 + (41 + 62 * len) * (1 - t));
                float width = (1.5f + 4 * len) * (1 - t);
                triangle[0] = new PointF(cx + dx * r1 - dy * width, cy + dy * r1 * 1.26f + dx * width);
                triangle[1] = new PointF(cx + dx * r2, cy + dy * r2 * 1.26f);
                triangle[2] = new PointF(cx + dx * r1 + dy * width, cy + dy * r1 * 1.26f - dx * width);
                g.FillPolygon(i % 3 == 0 ? core : ray, triangle);
            }
            for (int i = 0; i < 22; i++)
            {
                float a = (i * 41 % 23) / 23f;
                float x = cx + (i % 2 == 0 ? 1 : -1) * (71 + a * 102) * (.73f + .27f * ease);
                float y = 494 - (i * 53 % 170) - t * (285 + 124 * a);
                if (y > 24)
                    PaintDiamondSpark(g, x, y, (1.6f + 4 * a) * (1 - t), Tint(color, 210), Tint(bright, 250));
            }
        }
        finally { g.Restore(state); }
    }
}
