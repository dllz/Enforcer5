using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Enforcer5.Storage;
using Telegram.Bot.Types;

namespace Enforcer5.Detection
{
    /// <summary>
    /// What a False report teaches about content (Daniel, 2026-11-26). The files and texts of the reported posts are allowed
    /// for the signs that are about content, in that group and for anyone (<c>allowed_content</c>): the same sticker, image
    /// or text no longer sets them off there.
    /// <list type="bullet">
    /// <item><c>image_nsfw</c> by the file; a file allowed in <see cref="EverywhereFrom"/> groups is fine everywhere.</item>
    /// <item><c>same_as_newcomers</c> by the text's hash.</item>
    /// <item><c>similar_to_banned</c> by the file when both have one, else by the text.</item>
    /// <item><c>banned_media</c>: the file's ban in the group is lifted instead, so /blocked says what is true.</item>
    /// </list>
    /// Kept in memory per group, read once from PostgreSQL; the files fine everywhere are read again every
    /// <see cref="RefreshEvery"/>. Without PostgreSQL nothing is allowed and nothing is kept.
    /// </summary>
    internal static class AllowedContent
    {
        internal const int EverywhereFrom = 2;
        internal static TimeSpan RefreshEvery = TimeSpan.FromMinutes(10);

        private enum Key { Media, Text, Either }

        private static readonly Dictionary<string, Key> Signs = new()
        {
            [SignCatalog.ImageNsfw.Name] = Key.Media,
            [SignCatalog.SameAsNewcomers.Name] = Key.Text,
            [SignCatalog.SimilarToBanned.Name] = Key.Either
        };

        /// <summary>The signs a False report allows content for.</summary>
        internal static IReadOnlyCollection<string> ContentSigns => Signs.Keys;

        private sealed class Entry
        {
            internal readonly HashSet<(string Sign, string Media, string Text)> Items = new();
            internal bool Loaded;
        }

        private static readonly ConcurrentDictionary<long, Entry> Groups = new();
        private static HashSet<string> _everywhere = new();
        private static DateTime _everywhereRead = DateTime.MinValue;
        private static readonly SemaphoreSlim Reading = new(1, 1);

        /// <summary>Whether <paramref name="sign"/> about <paramref name="message"/> is content an admin marked fine here (or everywhere).</summary>
        internal static async Task<bool> AllowedAsync(long chatId, string sign, Message message)
        {
            if (message == null || !Signs.TryGetValue(sign, out var key) || !PostgresStorage.Ready) return false;
            var fingerprint = MessageFingerprint.Of(message);
            var media = fingerprint?.MediaUniqueId;
            var text = fingerprint?.TextHash;
            if (media == null && text == null) return false;
            if (sign == SignCatalog.ImageNsfw.Name && media != null && (await EverywhereAsync()).Contains(media)) return true;
            var entry = await EntryAsync(chatId);
            lock (entry) return entry.Items.Any(i => i.Sign == sign && Matches(key, i.Media, i.Text, media, text));
        }

        /// <summary>Whether an allowed item covers a message's file and text, by what the sign is about. Pure, for tests.</summary>
        private static bool Matches(Key key, string allowedMedia, string allowedText, string media, string text) => key switch
        {
            Key.Media => allowedMedia != null && allowedMedia == media,
            Key.Text => allowedText != null && allowedText == text,
            _ => allowedMedia != null && media != null ? allowedMedia == media : allowedText != null && allowedText == text
        };

        /// <summary>
        /// An admin marked the member's report false: what <paramref name="signs"/> fired on between <paramref name="from"/> and
        /// now is allowed in the group, and files the bot deleted as banned media are no longer banned there. Never throws.
        /// </summary>
        internal static async Task FalseReportAsync(long chatId, long userId, IReadOnlyCollection<string> signs, DateTimeOffset from, long actor)
        {
            if (!PostgresStorage.Ready) return;
            try
            {
                // Detections are written once a minute.
                await DetectionRecorder.FlushAsync();
                var now = new DateTimeOffset(Clock.UtcNow, TimeSpan.Zero);
                var content = signs.Where(Signs.ContainsKey).ToList();
                if (content.Count > 0)
                {
                    var added = await Repositories.AllowedContent.AllowFromDetectionsAsync(chatId, userId, from, now, content, actor, now);
                    var entry = await EntryAsync(chatId);
                    lock (entry)
                        foreach (var item in added) entry.Items.Add((item.Sign, item.MediaUniqueId, item.TextHash));
                    if (added.Any(a => a.Sign == SignCatalog.ImageNsfw.Name && a.MediaUniqueId != null)) _everywhereRead = DateTime.MinValue;
                }
                if (signs.Contains(SignCatalog.BannedMedia.Name))
                    foreach (var file in await Repositories.DetectionLog.MediaOfSignAsync(chatId, userId, SignCatalog.BannedMedia.Name, from, now))
                        BannedMedia.Remove(chatId, file);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Allowing what {userId} was falsely reported for in {chatId}");
            }
        }

        private static async Task<Entry> EntryAsync(long chatId)
        {
            var entry = Groups.GetOrAdd(chatId, _ => new Entry());
            lock (entry)
                if (entry.Loaded) return entry;
            IReadOnlyList<AllowedItem> stored;
            try
            {
                stored = await Repositories.AllowedContent.ForGroupAsync(chatId);
            }
            catch (Exception e)
            {
                // Nothing counts as allowed until it can be read; asked again next time.
                ErrorReporter.Report(e, $"Reading the content allowed in {chatId}");
                return entry;
            }
            lock (entry)
            {
                foreach (var item in stored) entry.Items.Add((item.Sign, item.MediaUniqueId, item.TextHash));
                entry.Loaded = true;
            }
            return entry;
        }

        private static async Task<HashSet<string>> EverywhereAsync()
        {
            if (Clock.UtcNow - _everywhereRead < RefreshEvery) return _everywhere;
            if (!Reading.Wait(0)) return _everywhere; // being read: what is known meanwhile
            try
            {
                _everywhere = (await Repositories.AllowedContent.MediaAllowedInAsync(SignCatalog.ImageNsfw.Name, EverywhereFrom)).ToHashSet();
                _everywhereRead = Clock.UtcNow;
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Reading the files fine everywhere");
                _everywhereRead = Clock.UtcNow; // not again at once
            }
            finally
            {
                Reading.Release();
            }
            return _everywhere;
        }

        internal static void ResetForTests()
        {
            Groups.Clear();
            _everywhere = new HashSet<string>();
            _everywhereRead = DateTime.MinValue;
            RefreshEvery = TimeSpan.FromMinutes(10);
        }
    }
}
