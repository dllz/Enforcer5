using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Enforcer5.Data;
using Enforcer5.Helpers;

namespace Enforcer5.Joins
{
    /// <summary>
    /// One captcha as it is shown: <see cref="Ask"/> (HTML) and the buttons under it, of which number
    /// <see cref="Right"/> is the answer.
    /// </summary>
    internal sealed record Captcha(string Ask, IReadOnlyList<string> Choices, int Right);

    /// <summary>The captcha types a group picks from, by the names stored in <c>group_settings</c>.</summary>
    internal static class CaptchaTypes
    {
        internal const string Button = "button", Sum = "sum", Emoji = "emoji";

        /// <summary>In the menu's order.</summary>
        private static readonly string[] All = { Button, Sum, Emoji };

        internal static IReadOnlyList<string> For(GroupConfig config) => All;

        /// <summary>The type itself, or the sum when the group cannot have it.</summary>
        internal static string Usable(string type, GroupConfig config) => For(config).Contains(type) ? type : Sum;

        internal static string Next(string type, GroupConfig config)
        {
            var types = For(config);
            return types[(types.ToList().IndexOf(Usable(type, config)) + 1) % types.Count];
        }

        /// <summary>Builds a captcha. Pure but for <paramref name="random"/>, for tests.</summary>
        internal static Captcha Create(string type, GroupConfig config, XDocument lang, Random random)
        {
            switch (Usable(type, config))
            {
                case Button:
                    return new Captcha("", new[] { Methods.GetLocaleString(lang, "captchaHuman") }, 0);
                case Emoji:
                    var emojis = Pick(Emojis, 8, random);
                    var wanted = random.Next(emojis.Count);
                    return new Captcha(Methods.GetLocaleString(lang, "captchaAskEmoji", emojis[wanted]), emojis, wanted);
                default:
                    int a = random.Next(1, 10), b = random.Next(1, 10);
                    var sums = Pick(Enumerable.Range(2, 17).Where(n => n != a + b), 5, random);
                    var right = random.Next(6);
                    sums.Insert(right, a + b);
                    return new Captcha(Methods.GetLocaleString(lang, "captchaAskSum", $"{a} + {b}"), sums.Select(s => s.ToString()).ToList(), right);
            }
        }

        private static readonly string[] Emojis =
        {
            "🐺", "🐱", "🐸", "🦁", "🐵", "🐔", "🐟", "🦋", "🍎", "🍌", "🍇", "🍕", "🚗", "✈️", "⚽", "🎸", "🌙", "🔥", "🌵", "🎈"
        };

        private static List<T> Pick<T>(IEnumerable<T> from, int count, Random random)
        {
            var all = from.ToArray();
            random.Shuffle(all);
            return all.Take(count).ToList();
        }
    }
}
