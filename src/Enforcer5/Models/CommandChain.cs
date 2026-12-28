using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Enforcer5.Helpers;

namespace Enforcer5.Models
{
    /// <summary>
    /// Several commands in one reply (Daniel, 2026-12-28): <c>/ban spamming /d</c> bans and deletes. Only
    /// <see cref="Followers"/>, which act on the message and never on a person, can be added to a command, straight after it
    /// or at the end; anywhere else they are part of its text. So the words of a reason never ban or warn anyone.
    /// </summary>
    internal static class CommandChain
    {
        private static readonly HashSet<string> Leaders = new(StringComparer.OrdinalIgnoreCase)
            { "ban", "tempban", "kick", "mute", "tempmute", "warn", "prewarn", "s", "d", "delmsg" };

        /// <summary>Save the message, delete it and the command, delete it.</summary>
        private static readonly HashSet<string> Followers = new(StringComparer.OrdinalIgnoreCase) { "s", "d", "delmsg" };

        private static readonly Regex Word = new(@"\S+");

        /// <summary>
        /// The commands in <paramref name="text"/> as if each were typed alone, in the order to run them: saving first, while
        /// the message is there, and deleting last. Null when it is not a chain.
        /// </summary>
        internal static IReadOnlyList<string> Split(string text, string myUsername)
        {
            if (string.IsNullOrEmpty(text) || text[0] != '/') return null;
            var words = Word.Matches(text);
            if (words.Count < 2 || Trigger(words[0].Value, myUsername) is not { } leader || !Leaders.Contains(leader)) return null;
            bool Follows(int i) => Trigger(words[i].Value, myUsername) is { } t && Followers.Contains(t);
            int from = 1, to = words.Count - 1;
            while (from <= to && Follows(from)) from++;
            while (to >= from && Follows(to)) to--;
            var added = words.Take(from).Skip(1).Concat(words.Skip(to + 1)).Select(w => Trigger(w.Value, myUsername).ToLowerInvariant()).ToList();
            if (added.Count == 0) return null;

            var own = from <= to ? " " + text[words[from].Index..(words[to].Index + words[to].Length)] : "";
            var parts = new List<(string Trigger, string Text)> { (leader.ToLowerInvariant(), words[0].Value + own) };
            foreach (var trigger in added)
                if (parts.All(p => p.Trigger != trigger)) parts.Add((trigger, "/" + trigger));
            // /d deletes what /delmsg does, and the command too.
            if (parts.Any(p => p.Trigger == "d")) parts.RemoveAll(p => p.Trigger == "delmsg");
            return parts.OrderBy(p => p.Trigger switch { "s" => 0, "d" or "delmsg" => 2, _ => 1 }).Select(p => p.Text).ToList();
        }

        /// <summary>The command a word is, when it is one for this bot.</summary>
        private static string Trigger(string word, string myUsername) =>
            word.Length > 1 && word[0] == '/' && CommandAddress.Parse(word[1..], myUsername) is { ForMe: true } address ? address.Trigger : null;
    }
}
