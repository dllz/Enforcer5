using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;

namespace Enforcer5.Data
{
    /// <summary>An admin's own captcha question (/menu, Join captcha, Questions): the first of <see cref="Answers"/> is right.</summary>
    internal sealed record CaptchaQuestion(string Question, string[] Answers)
    {
        internal const int MaxQuestions = 5, MaxLength = 300, MaxAnswers = 6, MaxAnswerLength = 40;

        /// <summary>
        /// A question as an admin types it: the question, the right answer and the wrong ones, each on a line. Null when it
        /// is not one (fewer than two answers, the same twice, too long).
        /// </summary>
        internal static CaptchaQuestion Parse(string text)
        {
            var lines = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length < 3 || lines.Length > MaxAnswers + 1 || lines[0].Length > MaxLength) return null;
            var answers = lines.Skip(1).ToArray();
            if (answers.Any(a => a.Length > MaxAnswerLength) || answers.Distinct(StringComparer.OrdinalIgnoreCase).Count() < answers.Length) return null;
            return new CaptchaQuestion(lines[0], answers);
        }
    }

    /// <summary>
    /// A group's join captcha (Daniel, 2026-12-22; <see cref="Joins.JoinRequests"/>), in <c>group_settings</c>. Off until an
    /// admin turns it on. The names of the types are in <see cref="Joins.CaptchaTypes"/>.
    /// </summary>
    internal sealed record JoinCaptchaConfig
    {
        public bool Enabled { get; init; }
        /// <summary>The captcha for someone with fewer Werewolf games than <see cref="SkipGames"/>.</summary>
        public string Type { get; init; } = "sum";
        /// <summary>The harder one, for someone with fewer games than <see cref="LowGames"/>.</summary>
        public string LowType { get; init; } = "image";
        /// <summary>0: nobody gets the harder one.</summary>
        public int LowGames { get; init; } = 1;
        /// <summary>From this many games no captcha at all; 0: games never skip it.</summary>
        public int SkipGames { get; init; } = 50;
        public bool ShowRules { get; init; }
        /// <summary>Wrong answers decline the request; otherwise it is left for the admins.</summary>
        public bool FailDeclines { get; init; } = true;
        public ImmutableList<CaptchaQuestion> Questions { get; init; } = ImmutableList<CaptchaQuestion>.Empty;

        internal static readonly JoinCaptchaConfig Default = new();

        internal string QuestionsJson => Questions.Count == 0 ? null : JsonSerializer.Serialize(Questions);

        internal static ImmutableList<CaptchaQuestion> ParseQuestions(string json) =>
            string.IsNullOrEmpty(json) ? ImmutableList<CaptchaQuestion>.Empty
                : JsonSerializer.Deserialize<List<CaptchaQuestion>>(json)!.ToImmutableList();

        // The questions by what they say: two lists read from the database are never the same object.
        public bool Equals(JoinCaptchaConfig other) =>
            other != null && Enabled == other.Enabled && Type == other.Type && LowType == other.LowType && LowGames == other.LowGames &&
            SkipGames == other.SkipGames && ShowRules == other.ShowRules && FailDeclines == other.FailDeclines &&
            QuestionsJson == other.QuestionsJson;

        public override int GetHashCode() => HashCode.Combine(Enabled, Type, LowType, LowGames, SkipGames, ShowRules, FailDeclines);
    }
}
