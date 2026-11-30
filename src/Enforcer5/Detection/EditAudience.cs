using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Enforcer5.Helpers;
using Telegram.Bot.Types;

namespace Enforcer5.Detection
{
    /// <summary>
    /// Who was around an edit (Daniel, 2026-11-30): the last <see cref="Kept"/> messages of each group in the Detection pilot,
    /// in memory only. A bot cannot see who read a message, so "seen" means members posting in the group after it; an edit
    /// to a post further up than <see cref="BuriedAfter"/> messages is in a part of the chat nobody is looking at
    /// (<see cref="EditCheck.Decide"/>). A restart forgets it: a post from before is treated as buried.
    /// </summary>
    internal static class EditAudience
    {
        /// <summary>Messages after a post from which it counts as scrolled away.</summary>
        internal const int BuriedAfter = 15;

        /// <summary>Messages kept per group: enough for the 10 minutes after an edit in a busy group.</summary>
        internal const int Kept = 300;

        private sealed record Seen(long MessageId, long UserId, bool IsBot, DateTime At);

        private sealed class Log
        {
            internal readonly Queue<Seen> Items = new();
        }

        private static readonly ConcurrentDictionary<long, Log> Chats = new();

        /// <summary>A new group message (not an edit), from anyone.</summary>
        internal static void Saw(Message message)
        {
            if (message?.Chat == null || message.Chat.Id >= 0 || !DetectionPilot.Includes(message.Chat.Id)) return;
            var log = Chats.GetOrAdd(message.Chat.Id, _ => new Log());
            var seen = new Seen(message.MessageId, message.From?.Id ?? 0, message.From?.IsBot == true || message.SenderChat != null,
                message.Date.ToUniversalTime());
            lock (log)
            {
                log.Items.Enqueue(seen);
                while (log.Items.Count > Kept) log.Items.Dequeue();
            }
        }

        /// <summary>
        /// How many messages came after <paramref name="messageId"/>; null when it is from before what is kept (before a
        /// restart, or long ago), so it is further up than anyone looks.
        /// </summary>
        internal static int? MessagesSince(long chatId, long messageId)
        {
            if (!Chats.TryGetValue(chatId, out var log)) return null;
            lock (log)
            {
                if (log.Items.Count == 0 || log.Items.Peek().MessageId > messageId) return null;
                return log.Items.Count(s => s.MessageId > messageId);
            }
        }

        /// <summary>Whether <paramref name="messageId"/> is further up than anyone looks.</summary>
        internal static bool Buried(int? messagesSince) => messagesSince is not { } n || n >= BuriedAfter;

        /// <summary>The people who posted since <paramref name="since"/>, other than <paramref name="except"/>, first ones first.</summary>
        internal static IReadOnlyList<long> PostersSince(long chatId, DateTime since, long except)
        {
            if (!Chats.TryGetValue(chatId, out var log)) return Array.Empty<long>();
            lock (log)
                return log.Items.Where(s => s.At >= since && !s.IsBot && s.UserId != 0 && s.UserId != except)
                    .Select(s => s.UserId).Distinct().ToList();
        }

        internal static void ResetForTests() => Chats.Clear();
    }
}
