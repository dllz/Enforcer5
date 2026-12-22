using System;
using System.Collections.Generic;
using System.Linq;
using SkiaSharp;

namespace Enforcer5.Joins
{
    /// <summary>
    /// The image captcha: a code of digits (every keyboard has them), drawn as bent strokes over noise. The digits are our
    /// own outlines: the SkiaSharp build here has no system fonts.
    /// </summary>
    internal static class CaptchaImage
    {
        internal const int Length = 5;
        private const int Width = 480, Height = 180;

        // Each digit's strokes, as points in a box 1 wide and 1.6 high.
        private static readonly float[][][] Digits =
        {
            new[] { new[] { .5f, 0, .15f, .25f, .05f, .8f, .15f, 1.35f, .5f, 1.6f, .85f, 1.35f, .95f, .8f, .85f, .25f, .5f, 0 } },
            new[] { new[] { .15f, .4f, .55f, 0, .55f, 1.6f }, new[] { .15f, 1.6f, .95f, 1.6f } },
            new[] { new[] { .08f, .4f, .2f, .1f, .5f, 0, .82f, .12f, .9f, .42f, .75f, .8f, .05f, 1.6f, .95f, 1.6f } },
            new[] { new[] { .08f, .2f, .4f, 0, .78f, .1f, .88f, .4f, .72f, .68f, .4f, .76f, .75f, .85f, .95f, 1.15f, .8f, 1.48f, .45f, 1.6f, .05f, 1.4f } },
            new[] { new[] { .7f, 1.6f, .7f, 0, .05f, 1.1f, .98f, 1.1f } },
            new[] { new[] { .88f, 0, .2f, 0, .12f, .72f, .5f, .6f, .85f, .75f, .95f, 1.1f, .82f, 1.45f, .45f, 1.6f, .06f, 1.42f } },
            new[] { new[] { .8f, .05f, .4f, .25f, .12f, .75f, .08f, 1.2f, .25f, 1.52f, .55f, 1.6f, .85f, 1.45f, .94f, 1.12f, .78f, .82f, .48f, .74f, .2f, .88f, .08f, 1.15f } },
            new[] { new[] { .05f, 0, .95f, 0, .35f, 1.6f }, new[] { .3f, .8f, .8f, .8f } },
            new[] { new[] { .5f, .74f, .2f, .6f, .14f, .3f, .3f, .05f, .5f, 0, .7f, .05f, .86f, .3f, .8f, .6f, .5f, .74f, .15f, .92f, .05f, 1.2f, .2f, 1.5f, .5f, 1.6f, .8f, 1.5f, .95f, 1.2f, .85f, .92f, .5f, .74f } },
            new[] { new[] { .92f, .45f, .8f, .75f, .5f, .86f, .2f, .75f, .06f, .45f, .18f, .12f, .48f, 0, .78f, .1f, .92f, .4f, .88f, .9f, .6f, 1.35f, .25f, 1.6f } }
        };

        internal static string NewCode(Random random) =>
            string.Concat(Enumerable.Range(0, Length).Select(_ => (char)('0' + random.Next(10))));

        /// <summary>What someone typed as plain digits (Arabic and Persian ones too), spaces left out; null when it is no code.</summary>
        internal static string Typed(string text)
        {
            if (text == null || text.Length > 3 * Length) return null;
            var digits = text.Where(c => !char.IsWhiteSpace(c)).ToArray();
            return digits.Length > 0 && digits.All(char.IsDigit)
                ? string.Concat(digits.Select(c => (char)('0' + (int)char.GetNumericValue(c)))) : null;
        }

        /// <summary>The code as a PNG.</summary>
        internal static byte[] Draw(string code, Random random)
        {
            using var surface = SKSurface.Create(new SKImageInfo(Width, Height));
            var canvas = surface.Canvas;
            canvas.Clear(SKColor.FromHsl(random.Next(360), 35, 92));
            float Between(double low, double high) => (float)(low + random.NextDouble() * (high - low));
            SKColor Ink() => SKColor.FromHsl(random.Next(360), 65, Between(28, 42));

            float phaseX = Between(0, 6.28), phaseY = Between(0, 6.28), bendX = Between(5, 8), bendY = Between(7, 12);
            // One wave through the whole image, so the digits lean and stretch into each other.
            SKPoint Bend(float x, float y) => new(x + bendX * MathF.Sin(y / 28 + phaseX), y + bendY * MathF.Sin(x / 45 + phaseY));
            void Stroke(IReadOnlyList<SKPoint> points, float width, SKColor color)
            {
                using var paint = new SKPaint
                {
                    IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = width, Color = color,
                    StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round
                };
                for (var i = 1; i < points.Count; i++)
                {
                    var last = Bend(points[i - 1].X, points[i - 1].Y);
                    for (var step = 1; step <= 8; step++)
                    {
                        var t = step / 8f;
                        var next = Bend(points[i - 1].X + (points[i].X - points[i - 1].X) * t, points[i - 1].Y + (points[i].Y - points[i - 1].Y) * t);
                        canvas.DrawLine(last, next, paint);
                        last = next;
                    }
                }
            }

            for (var i = 0; i < code.Length; i++)
            {
                float size = Between(50, 62), turn = Between(-.3, .3), left = 38 + i * 84 + Between(-6, 6), top = Height / 2f - size * .8f + Between(-10, 10);
                var ink = Ink();
                foreach (var stroke in Digits[code[i] - '0'])
                {
                    var points = new List<SKPoint>();
                    for (var p = 0; p < stroke.Length; p += 2)
                    {
                        float x = (stroke[p] - .5f) * size, y = (stroke[p + 1] - .8f) * size;
                        points.Add(new SKPoint(left + size / 2 + x * MathF.Cos(turn) - y * MathF.Sin(turn),
                            top + size * .8f + x * MathF.Sin(turn) + y * MathF.Cos(turn)));
                    }
                    Stroke(points, Between(7, 10), ink);
                }
            }
            for (var i = 0; i < 5; i++)
                Stroke(new[] { new SKPoint(-10, Between(10, Height - 10)), new SKPoint(Width / 2f, Between(10, Height - 10)), new SKPoint(Width + 10, Between(10, Height - 10)) },
                    Between(2, 4), Ink());
            using (var dots = new SKPaint { IsAntialias = true })
                for (var i = 0; i < 160; i++)
                {
                    dots.Color = Ink();
                    canvas.DrawCircle(Between(0, Width), Between(0, Height), Between(1, 2.6), dots);
                }
            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 90);
            return data.ToArray();
        }
    }
}
