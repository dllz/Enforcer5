using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Detection.Ml;
using Enforcer5.Helpers;
using Telegram.Bot.Types;

namespace Enforcer5.Detection
{
    /// <summary>
    /// What ordinary talk in a group looks like (Daniel, 2027-01-02), for <see cref="SimilarToBanned"/>: a removed message that
    /// is like what everyone there says is no reason to flag the next one, nor is a post closer to ordinary talk than to what
    /// was removed.
    /// <para>
    /// A sample of established members' messages is embedded in the pilot's groups that compare texts: one a minute per group and
    /// one an hour per member at most, the <see cref="Most"/> newest kept as vectors (<c>message_embeddings</c>, purpose
    /// <c>normal</c>), never the text. Messages that were removed, and those of members removed for abuse, do not count.
    /// </para>
    /// <para>
    /// <b>Only recorded for now</b>: each match, and each near miss from <see cref="From"/>, says in its evidence
    /// (<c>normal</c>) whether it would be reported under this rule (<c>tools/tuning/normal-chat.sql</c>).
    /// </para>
    /// </summary>
    internal static class NormalChat
    {
        internal const int Most = 2000;

        /// <summary>A group with fewer of its own is topped up with other groups'; with fewer than this after that, it cannot tell.</summary>
        internal static int Enough = DefaultEnough;
        private const int DefaultEnough = 1000;

        /// <summary>
        /// How alike counts under the rule: below the live threshold, since ordinary talk is told apart. In the eval 0.86 with
        /// 2,000 ordinary messages flagged as few harmless messages as 0.9 alone, and still found all English variants.
        /// </summary>
        internal const double From = 0.86;

        internal static readonly TimeSpan PerGroup = TimeSpan.FromMinutes(1);
        internal static readonly TimeSpan PerMember = TimeSpan.FromHours(1);
        internal static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(1);
        internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(10);
        private const int MostSources = 50;

        private static readonly ConcurrentDictionary<long, DateTime> LastInGroup = new();
        private static readonly ConcurrentDictionary<(long Chat, long User), DateTime> LastOfMember = new();

        private sealed record Known(NormalTexts Texts, DateTime FreshUntil);

        private static readonly ConcurrentDictionary<long, Known> Groups = new();

        // ------------------------------------------------------------------ the sample

        /// <summary>An established member's message, from dispatched work: embedded and kept when one is due.</summary>
        internal static async Task SampleAsync(long chatId, long userId, Message message, string text)
        {
            if (!Due(chatId, userId)) return;
            var client = Embeddings.Client;
            if (client == null || !await Embeddings.StorageAsync()) return;
            if (await Embeddings.AwaitAsync(Embeddings.TextAsync(text)) is not { } vector) return;
            await SimilarToBanned.SaveAsync(chatId, userId, message.MessageId, client.TextModel, "normal", vector);
        }

        private static bool Due(long chatId, long userId)
        {
            var now = Clock.UtcNow;
            if (LastInGroup.TryGetValue(chatId, out var group) && now - group < PerGroup) return false;
            if (LastOfMember.TryGetValue((chatId, userId), out var member) && now - member < PerMember) return false;
            LastInGroup[chatId] = now;
            LastOfMember[(chatId, userId)] = now;
            if (LastOfMember.Count > 10_000)
                foreach (var old in LastOfMember.Where(m => now - m.Value >= PerMember).Select(m => m.Key).ToList()) LastOfMember.TryRemove(old, out _);
            return true;
        }

        // ------------------------------------------------------------------ the comparison

        /// <summary>
        /// What the rule makes of a text with <paramref name="vector"/>, for the record; null when that is not known.
        /// <paramref name="sources"/>: the removed messages it is like, the closest first.
        /// </summary>
        internal static async Task<JsonObject> DescribeAsync(long chatId, string model, float[] vector,
            IEnumerable<(EmbeddingReference Reference, double Similarity)> sources)
        {
            if (await ForAsync(chatId, model) is not { } normal) return null;
            var verdict = Judge(normal.Vectors, vector, sources.TakeWhile(s => s.Similarity >= From).Take(MostSources));
            var described = new JsonObject { ["of"] = normal.Vectors.Count, ["own"] = normal.Own };
            if (normal.Vectors.Count < Enough) described["state"] = "few";
            else
            {
                described["state"] = verdict.Source != null ? "report" : "ordinary";
                described["message"] = Math.Round(verdict.ToNormal, 3);
                if (verdict.Source != null) described["source"] = verdict.Source.Ref;
            }
            return described;
        }

        /// <summary>
        /// The closest source that is not ordinary talk itself and that the message is closer to than to any ordinary one;
        /// null when there is none. Pure.
        /// </summary>
        internal static (EmbeddingReference Source, double ToNormal) Judge(IReadOnlyList<float[]> normal, float[] vector,
            IEnumerable<(EmbeddingReference Reference, double Similarity)> sources)
        {
            var toNormal = Nearest(normal, vector);
            foreach (var (reference, similarity) in sources)
            {
                if (similarity <= toNormal) break; // the rest are further still
                if (Nearest(normal, reference.Vector) < From) return (reference, toNormal);
            }
            return (null, toNormal);
        }

        private static double Nearest(IReadOnlyList<float[]> normal, float[] vector)
        {
            var best = 0d;
            foreach (var one in normal) best = Math.Max(best, Vectors.Cosine(one, vector));
            return best;
        }

        private static async Task<NormalTexts> ForAsync(long chatId, string model)
        {
            var now = Clock.UtcNow;
            if (Groups.TryGetValue(chatId, out var known) && known.FreshUntil > now) return known.Texts;
            try
            {
                if (!await Embeddings.StorageAsync()) return null;
                var texts = await Repositories.Embeddings.NormalAsync(chatId, model, Most, Enough);
                Groups[chatId] = new Known(texts, now + RefreshEvery);
                return texts;
            }
            catch (Exception e)
            {
                // The match itself goes on without it.
                ErrorReporter.Report(e, $"Reading what ordinary talk looks like in {chatId}");
                Groups[chatId] = new Known(known?.Texts, now + RetryAfterFailure);
                return known?.Texts;
            }
        }

        internal static void ResetForTests()
        {
            LastInGroup.Clear();
            LastOfMember.Clear();
            Groups.Clear();
            Enough = DefaultEnough;
        }
    }
}
