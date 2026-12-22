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
    internal sealed record Captcha(string Ask, IReadOnlyList<string> Choices, int Right)
    {
        /// <summary>The code in the image, which they type; null for one with buttons.</summary>
        internal string Code { get; init; }

        /// <summary>The group's rules as this captcha needs them shown (with a word hidden in them); null when it does not.</summary>
        internal string Rules { get; init; }
    }

    /// <summary>The captcha types a group picks from, by the names stored in <c>group_settings</c>.</summary>
    internal static class CaptchaTypes
    {
        internal const string Button = "button", Sum = "sum", Emoji = "emoji", Image = "image", Quiz = "quiz", Random = "random";

        /// <summary>Longer rules leave no room for the hidden word in one message (4096).</summary>
        internal const int MaxQuizRules = 4000;

        /// <summary>In the menu's order.</summary>
        private static readonly string[] All = { Button, Sum, Emoji, Image, Quiz, Random };

        /// <summary>What random picks from.</summary>
        private static readonly string[] Mixed = { Sum, Emoji, Image };

        /// <summary>The types the group can have: the rules quiz needs rules or the admins' own questions.</summary>
        internal static IReadOnlyList<string> For(GroupConfig config) =>
            HasQuiz(config) ? All : All.Where(t => t != Quiz).ToArray();

        private static bool HasQuiz(GroupConfig config) =>
            config.Captcha.Questions.Count > 0 ||
            config.Text(ContentKind.Rules) is { } rules && !string.IsNullOrWhiteSpace(rules) && rules.Length <= MaxQuizRules;

        /// <summary>The type itself, or the sum when the group cannot have it.</summary>
        internal static string Usable(string type, GroupConfig config) => For(config).Contains(type) ? type : Sum;

        internal static string Next(string type, GroupConfig config)
        {
            var types = For(config);
            return types[(types.ToList().IndexOf(Usable(type, config)) + 1) % types.Count];
        }

        private const int QuizChoices = 6;

        /// <summary>Builds a captcha. Pure but for <paramref name="random"/>, for tests.</summary>
        /// <param name="lang">The person's language: what they are asked.</param>
        /// <param name="groupLang">The group's: what is hidden in its rules, so it reads like them (Daniel, 2026-12-22).</param>
        internal static Captcha Create(string type, GroupConfig config, XDocument lang, XDocument groupLang, Random random)
        {
            if (type == Random) type = Mixed[random.Next(Mixed.Length)];
            switch (Usable(type, config))
            {
                case Button:
                    return new Captcha("", new[] { Methods.GetLocaleString(lang, "captchaHuman") }, 0);
                case Emoji:
                    var emojis = Pick(Emojis, 8, random);
                    var wanted = random.Next(emojis.Count);
                    return new Captcha(Methods.GetLocaleString(lang, "captchaAskEmoji", emojis[wanted]), emojis, wanted);
                case Image:
                    return new Captcha(Methods.GetLocaleString(lang, "captchaAskImage"), Array.Empty<string>(), -1) { Code = CaptchaImage.NewCode(random) };
                case Quiz when config.Captcha.Questions.Count > 0:
                    // The admins' own questions, about rules that are shown with them.
                    var question = config.Captcha.Questions[random.Next(config.Captcha.Questions.Count)];
                    var answers = Pick(question.Answers, question.Answers.Length, random);
                    return new Captcha($"<b>{question.Question.FormatHTML()}</b>", answers, answers.IndexOf(question.Answers[0]))
                    {
                        Rules = config.Text(ContentKind.Rules)
                    };
                case Quiz:
                    var words = Pick(QuizWords(groupLang, config.Text(ContentKind.Rules)), QuizChoices, random);
                    var hidden = random.Next(words.Count);
                    return new Captcha(Methods.GetLocaleString(lang, "captchaAskQuiz"), words, hidden)
                    {
                        Rules = Hide(config.Text(ContentKind.Rules), Methods.GetLocaleString(groupLang, "captchaQuizLine", words[hidden]), random)
                    };
                default:
                    int a = random.Next(1, 10), b = random.Next(1, 10);
                    var sums = Pick(Enumerable.Range(2, 17).Where(n => n != a + b), 5, random);
                    var right = random.Next(6);
                    sums.Insert(right, a + b);
                    return new Captcha(Methods.GetLocaleString(lang, "captchaAskSum", $"{a} + {b}"), sums.Select(s => s.ToString()).ToList(), right);
            }
        }

        /// <summary>
        /// The rules with <paramref name="line"/> as a line of its own somewhere in them, not before the first. Plain text,
        /// so it may stand inside any formatting that spans lines.
        /// </summary>
        internal static string Hide(string rules, string line, Random random)
        {
            var lines = rules.Trim().Split('\n').ToList();
            lines.Insert(random.Next(1, lines.Count + 1), line);
            return string.Join('\n', lines);
        }

        /// <summary>
        /// The words the quiz hides (<c>captchaQuizWords</c>, separated by commas) in the group's language, without those
        /// the rules use themselves: they would look like the answer too.
        /// </summary>
        internal static IReadOnlyList<string> QuizWords(XDocument groupLang, string rules)
        {
            var all = Methods.GetLocaleString(groupLang, "captchaQuizWords")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var free = all.Where(w => !rules.Contains(w, StringComparison.OrdinalIgnoreCase)).ToArray();
            return free.Length >= QuizChoices ? free : all;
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
