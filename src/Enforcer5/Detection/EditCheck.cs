using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Detection.Images;
using Enforcer5.Helpers;
using Enforcer5.Models;
using StackExchange.Redis;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Enforcer5.Detection
{
    /// <summary>
    /// The edit rules (design section 4, build step 8). An attack edits old posts into something against
    /// Telegram's terms (copyrighted or illegal media), which other accounts then report to get the group
    /// deleted. Telegram sends the post's original date with every edit, and both kinds need a record:
    /// <list type="bullet">
    /// <item>every media message is recorded as its type and file unique id, in
    /// <c>media:{chat}:{yyyyMMdd of the post}</c> (field: message id), kept <see cref="Window"/>; text writes
    /// nothing, and the record starts when the bot starts recording in the chat (<c>media:since:{chat}</c>);</item>
    /// <item>an edit that changes the type or the file, or turns a post from since then without a record
    /// (text) into media, is <c>edit_swap</c>: reported and deleted, always;</item>
    /// <item>every message's text or caption (with the addresses of its hidden links) is recorded as a short
    /// hash, in <c>edittext:{chat}:{yyyyMMdd of the post}</c>, kept <see cref="TextWindow"/>: members can edit
    /// for 48 hours (Telegram's edit_time_limit);</item>
    /// <item>an edit more than <see cref="LateAfter"/> after the post whose text differs from the record is
    /// <c>edit_late</c>: by default reported and deleted for new members, reported for established ones (each
    /// group can change it under /menu → Detection → Edits). Without a record, or with the same text, it is
    /// nothing: Telegram sends an edit of every recent post of a member whose tag an admin or a bot changed,
    /// with a new edit date and nothing changed (2026-10-29, 70 posts of 3 members reported in one group).</item>
    /// </list>
    /// Admins and approved members are left out (the engine). The admins' report says what changed and when;
    /// a deleted post is quoted, its file only sent to an admin who asks (<see cref="DeletedPost"/>). Two HGETs per edit; pipelined HSETs per message, never waited for.
    /// </summary>
    internal static class EditCheck
    {
        internal static readonly TimeSpan Window = TimeSpan.FromDays(31);
        internal static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(10);
        /// <summary>How long a post's text is kept: Telegram lets members edit for 48 hours, plus a margin.</summary>
        internal static readonly TimeSpan TextWindow = TimeSpan.FromDays(3);

        internal static string RecordKey(long chatId, DateTime postedUtc) =>
            $"media:{chatId}:{postedUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

        internal static string SinceKey(long chatId) => $"media:since:{chatId}";

        internal static string TextKey(long chatId, DateTime postedUtc) =>
            $"edittext:{chatId}:{postedUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

        /// <summary>
        /// What a post says, as a short hash: the text or caption exactly as written, and the address of every
        /// hidden link (a link swapped under the same words is a change). Formatting alone is not. Never null.
        /// </summary>
        internal static string TextHash(Message message)
        {
            var text = new StringBuilder(message.Text ?? message.Caption ?? "");
            foreach (var entity in (IEnumerable<MessageEntity>)message.Entities ?? message.CaptionEntities ?? Array.Empty<MessageEntity>())
                if (entity.Url != null) text.Append('\n').Append(entity.Url);
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
            return Convert.ToBase64String(hash, 0, 9);
        }

        /// <summary>
        /// Where a post points: each link, hidden link address, @mention and mentioned person, as a short hash, sorted. An edit
        /// that adds one is one that matters (Daniel, 2026-11-30); rewording and typo fixes add none. Pure.
        /// </summary>
        internal static IReadOnlyList<string> Targets(Message message)
        {
            var text = message.Text ?? message.Caption ?? "";
            var entities = (IEnumerable<MessageEntity>)message.Entities ?? message.CaptionEntities ?? Array.Empty<MessageEntity>();
            var targets = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var entity in entities)
            {
                string target = entity.Type switch
                {
                    MessageEntityType.TextLink => entity.Url,
                    MessageEntityType.TextMention => entity.User == null ? null : "u:" + entity.User.Id,
                    MessageEntityType.Url or MessageEntityType.Mention when entity.Offset >= 0 && entity.Offset + entity.Length <= text.Length =>
                        text.Substring(entity.Offset, entity.Length),
                    _ => null
                };
                if (string.IsNullOrWhiteSpace(target)) continue;
                var normal = target.Trim().ToLowerInvariant();
                if (normal.StartsWith("https://")) normal = normal[8..];
                else if (normal.StartsWith("http://")) normal = normal[7..];
                normal = normal.TrimEnd('/');
                targets.Add(Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(normal)), 0, 6));
                if (targets.Count >= 20) break;
            }
            return targets.ToList();
        }

        /// <summary>What is kept of a post's text: <c>{hash}|{target,target}</c> (<see cref="TextHash"/>, <see cref="Targets"/>).</summary>
        internal static string TextRecord(Message message) => $"{TextHash(message)}|{string.Join(",", Targets(message))}";

        /// <summary>A kept record's hash and targets; targets null for a record from before they were kept.</summary>
        internal static (string Hash, IReadOnlyList<string> Targets) ParseRecord(string record)
        {
            if (record == null) return (null, null);
            var bar = record.IndexOf('|');
            if (bar < 0) return (record, null);
            var list = record[(bar + 1)..];
            return (record[..bar], list.Length == 0 ? Array.Empty<string>() : list.Split(','));
        }

        /// <summary>Whether the edit points somewhere the post did not; false when what it pointed at is not known.</summary>
        internal static bool AddsTarget(IReadOnlyList<string> before, IReadOnlyList<string> after) =>
            before != null && after.Any(t => !before.Contains(t));

        /// <summary>What a post was: its type and its file's unique id; null for text and anything without a file.</summary>
        internal static string Describe(Message message)
        {
            var id = MessageFingerprint.MediaIdOf(message);
            return id == null ? null : $"{MessageFingerprint.ContentTypeOf(message)}:{id}";
        }

        /// <summary>A new group message: its text and media are recorded, fire and forget. Admins' posts are not (when known without a lookup).</summary>
        internal static void Record(MessageContext ctx)
        {
            try
            {
                var message = ctx.Message;
                if (!DetectionPilot.Includes(ctx.ChatId)) return;
                if (message.SenderChat != null || AdminDirectory.IsKnownAdmin(ctx.ChatId, ctx.UserId)) return;
                var posted = message.Date.ToUniversalTime();
                var db = Redis.db;
                RecordText(db, ctx.ChatId, message.MessageId, posted, TextRecord(message));
                var what = Describe(message);
                if (what == null) return;
                var key = RecordKey(ctx.ChatId, posted);
                _ = db.HashSetAsync(key, message.MessageId, what, flags: CommandFlags.FireAndForget);
                var ttl = posted.Date + Window + TimeSpan.FromDays(1) - Clock.UtcNow;
                if (ttl > TimeSpan.Zero) _ = db.KeyExpireAsync(key, ttl, CommandFlags.FireAndForget);
                _ = db.StringSetAsync(SinceKey(ctx.ChatId), new DateTimeOffset(posted).ToUnixTimeSeconds(), null, When.NotExists,
                    CommandFlags.FireAndForget);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Recording the media of a message in {ctx.ChatId}");
            }
        }

        private static void RecordText(IDatabase db, long chatId, long messageId, DateTime postedUtc, string record)
        {
            var ttl = postedUtc.Date + TextWindow + TimeSpan.FromDays(1) - Clock.UtcNow;
            if (ttl <= TimeSpan.Zero) return;
            var key = TextKey(chatId, postedUtc);
            _ = db.HashSetAsync(key, messageId, record, flags: CommandFlags.FireAndForget);
            _ = db.KeyExpireAsync(key, ttl, CommandFlags.FireAndForget);
        }

        /// <summary>What an edit was, for the engine; pure, for tests.</summary>
        /// <param name="before">The record of the post, or null.</param>
        /// <param name="after">What it is now (<see cref="Describe"/>), null for text.</param>
        /// <param name="recordingSince">Since when posts in the chat are recorded; null when never.</param>
        /// <param name="textBefore">The recorded <see cref="TextHash"/> of the post, or null when there is none.</param>
        /// <param name="textAfter">Its <see cref="TextHash"/> now.</param>
        internal static EditFinding Judge(string before, string after, DateTime postedUtc, DateTime editedUtc, DateTime? recordingSince,
            string textBefore, string textAfter)
        {
            var age = editedUtc - postedUtc;
            if (before != null && before != after)
                return new EditFinding(SignCatalog.EditSwap.Name, Type(before), after == null ? "text" : Type(after), age);
            if (before == null && after != null && recordingSince is { } since && postedUtc >= since && age < Window)
                return new EditFinding(SignCatalog.EditSwap.Name, "text", Type(after), age);
            // Only a change we can see: an edit Telegram sends with nothing changed (a member's tag set) is nothing.
            if (age > LateAfter && textBefore != null && textBefore != textAfter)
                return new EditFinding(SignCatalog.EditLate.Name, null, null, age);
            return null;
        }

        private static string Type(string record) => record.Split(':')[0];

        /// <summary>
        /// What to do about an edit the rules found (Daniel, 2026-11-30): data from the 30 days before showed swaps within
        /// minutes of posting and reworded text were nearly all marked false, while the attack edits posts nobody is looking at.
        /// <list type="bullet">
        /// <item>a swap into media the scan flags, or that could not be scanned: deleted and reported;</item>
        /// <item>a swap by a new member: deleted and reported;</item>
        /// <item>an established member's clean swap in a post further up (<see cref="EditAudience.Buried"/>): reported (the
        /// swap setting's Report), deleted only when the group asks (its Delete); in a recent post: watched for 10 minutes
        /// (<see cref="EditWatch"/>), scored only for now;</item>
        /// <item>a late text edit that adds a link or mention: a new member's deleted (Delete new members' late edits) and
        /// reported; an established member's reported further up, watched in a recent post;</item>
        /// <item>a late text edit that adds none: scored only, unless the group reports established members' edits.</item>
        /// </list>
        /// A member reporting the edited post later deletes it (<see cref="EditWatch.OnMemberReport"/>). Pure, for tests.
        /// </summary>
        internal static EditDecision Decide(EditFinding finding, EditContext context, SignPolicy swap, SignPolicy late)
        {
            var buried = EditAudience.Buried(context.MessagesSince);
            if (finding.Sign == SignCatalog.EditSwap.Name)
            {
                if (context.Scan == EditScan.Flagged) return new EditDecision(true, true, false, "nsfw");
                if (context.Scan == EditScan.Unknown) return new EditDecision(true, true, false, "unscanned");
                if (context.Newcomer) return new EditDecision(true, true, false, "newcomer");
                return buried
                    ? new EditDecision(swap.Delete, swap.Report, false, "buried")
                    : new EditDecision(false, false, swap.Report, "recent");
            }
            if (!context.AddsLink)
                return new EditDecision(false, !context.Newcomer && !late.QuietEstablished && late.Report, false, "plain");
            if (context.Newcomer) return new EditDecision(late.DeleteNewcomers, late.Report, false, "newcomer");
            return buried
                ? new EditDecision(false, late.Report, false, "buried")
                : new EditDecision(false, false, late.Report, "recent");
        }

        /// <summary>An edited group message. Runs as dispatched work; never throws.</summary>
        internal static async Task OnEditAsync(MessageContext ctx)
        {
            try
            {
                var message = ctx.Message;
                if (message.SenderChat != null || message.From == null || message.From.IsBot || ctx.Watched) return;
                if (!await DetectionPilot.IncludesAsync(ctx.ChatId)) return;
                // Sent through an inline bot the group trusts (a whisper bot replacing its placeholder): the bot made
                // the edit, not the member. An untrusted one is checked: it could rewrite a post after the checks.
                if (message.ViaBot != null && await BotGuard.IsTrustedHereAsync(ctx.ChatId, message.ViaBot)) return;
                var posted = message.Date.ToUniversalTime();
                var edited = (message.EditDate ?? ctx.ReceivedAt).ToUniversalTime();
                var after = Describe(message);
                var db = Redis.db;
                var key = RecordKey(ctx.ChatId, posted);
                var textAfter = TextRecord(message);
                var (hashAfter, targetsAfter) = ParseRecord(textAfter);
                var record = db.HashGetAsync(key, message.MessageId);
                var since = db.StringGetAsync(SinceKey(ctx.ChatId));
                var text = db.HashGetAsync(TextKey(ctx.ChatId, posted), message.MessageId);
                await Task.WhenAll(record, since, text);
                DateTime? recordingSince = since.Result.HasValue && long.TryParse(since.Result.ToString(), out var unix)
                    ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
                    : null;
                var before = record.Result.HasValue ? record.Result.ToString() : null;
                var (hashBefore, targetsBefore) = ParseRecord(text.Result.HasValue ? text.Result.ToString() : null);
                var finding = Judge(before, after, posted, edited, recordingSince, hashBefore, hashAfter);

                // So a second edit is compared with the first.
                if (hashBefore != null && hashBefore != hashAfter)
                    RecordText(db, ctx.ChatId, message.MessageId, posted, textAfter);

                // The record follows the post, so a second swap is compared with the first.
                if (after != null && after != before && posted > Clock.UtcNow - Window)
                    _ = db.HashSetAsync(key, message.MessageId, after, flags: CommandFlags.FireAndForget);
                if (finding == null) return;

                var policy = ctx.Policy ?? await DetectionSettings.GetAsync(ctx.ChatId);
                var trust = await MemberTrust.OfAsync(ctx.ChatId, ctx.UserId);
                var swap = finding.Sign == SignCatalog.EditSwap.Name;
                var scan = swap ? await ScanAsync(message, policy) : EditScan.None;
                var context = new EditContext(trust == TrustLevel.New, EditAudience.MessagesSince(ctx.ChatId, message.MessageId), scan,
                    !swap && AddsTarget(targetsBefore, targetsAfter));
                var decision = Decide(finding, context, policy.Engine.For(SignCatalog.EditSwap.Name), policy.Engine.For(SignCatalog.EditLate.Name));

                var lang = ctx.Lang ?? Methods.GetGroupLanguage(ctx.ChatId).Doc;
                var hit = new SignHit(finding.Sign, System.Text.Json.JsonSerializer.Serialize(new
                {
                    from = finding.From, to = finding.To, minutes = (long)finding.Age.TotalMinutes,
                    messages_since = context.MessagesSince, buried = EditAudience.Buried(context.MessagesSince),
                    scan = scan == EditScan.None ? null : scan.ToString().ToLowerInvariant(), adds_link = swap ? (bool?)null : context.AddsLink,
                    why = decision.Why, watch = decision.Watch
                }))
                {
                    Detail = Detail(lang, finding, context),
                    Delete = decision.Delete,
                    Report = decision.Report,
                    // Only scored: one such edit alone never reaches the report level (a swap weighs 3, the level is 3).
                    Weight = decision.Delete || decision.Report ? null : 1
                };
                var outcome = await DetectionEngine.HitAsync(ctx.ChatId, ctx.UserId, message, hit);
                if (outcome == null) return;
                EditWatch.Flagged(ctx.ChatId, message.MessageId, ctx.UserId);
                if (decision.Watch && outcome.Acted) EditWatch.Watch(ctx.ChatId, ctx.UserId, message, edited);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Checking an edit in {ctx.ChatId}");
            }
        }

        /// <summary>
        /// The NSFW models' look at the media a post was swapped into (Daniel, 2026-11-30), whether or not the group turned
        /// the NSFW check on: Clean for what holds no image (audio, a voice message, a file that is neither image nor video),
        /// Unknown when it holds one that could not be read (no models, nothing to download).
        /// </summary>
        private static async Task<EditScan> ScanAsync(Message message, DetectionPolicy policy)
        {
            var picked = NsfwSigns.Pick(message);
            var visual = message.Photo != null || message.Sticker != null || message.Animation != null || message.Video != null ||
                         message.VideoNote != null || message.Document is { } doc && MediaFiles.Classify(doc.MimeType, doc.FileName) != null;
            if (picked == null) return visual ? EditScan.Unknown : EditScan.Clean;
            if (!ImageScans.Enabled) return EditScan.Unknown;
            var thresholds = NsfwThresholds.For(policy);
            var (_, score) = await NsfwSigns.ScorePickedAsync(picked, thresholds: thresholds);
            if (score == null) return visual ? EditScan.Unknown : EditScan.Clean;
            return score.Flagged(thresholds) ? EditScan.Flagged : EditScan.Clean;
        }

        /// <summary>The report's line about the edit: what changed and when, then where and what the scan or the text says.</summary>
        internal static string Detail(XDocument lang, EditFinding finding, EditContext context)
        {
            var parts = new List<string> { Detail(lang, finding) };
            if (context.Scan == EditScan.Flagged) parts.Add(Methods.GetLocaleStringNoFormat(lang, "editNsfwDetail"));
            if (context.AddsLink) parts.Add(Methods.GetLocaleStringNoFormat(lang, "editAddsLinkDetail"));
            if (EditAudience.Buried(context.MessagesSince))
                parts.Add(context.MessagesSince is { } n
                    ? Methods.GetLocaleStringNoFormat(lang, "editBuriedDetail", n)
                    : Methods.GetLocaleStringNoFormat(lang, "editOlderDetail"));
            return string.Join(", ", parts);
        }

        /// <summary>"photo replaced by a sticker, 21 days after posting": what changed and when, never the content.</summary>
        internal static string Detail(XDocument lang, EditFinding finding)
        {
            var when = Age(lang, finding.Age);
            return finding.From == null
                ? Methods.GetLocaleStringNoFormat(lang, "editLateDetail", when)
                : Methods.GetLocaleStringNoFormat(lang, "editSwapDetail", TypeName(lang, finding.From), TypeName(lang, finding.To), when);
        }

        // The types with a name of their own; any other is "media".
        private static readonly string[] Named = { "text", "photo", "video", "gif", "sticker", "document", "voice", "audio", "videonote" };

        private static string TypeName(XDocument lang, string type) => Methods.GetLocaleStringNoFormat(lang, TypeKey(type));

        /// <summary>The string naming a kind of message (<see cref="MessageFingerprint.ContentTypeOf"/>).</summary>
        internal static string TypeKey(string type) => Array.IndexOf(Named, type) >= 0 ? $"editType_{type}" : "editType_other";

        private static string Age(XDocument lang, TimeSpan age) =>
            age.TotalDays >= 1 ? Methods.GetLocaleStringNoFormat(lang, "editAgeDays", (int)age.TotalDays)
            : age.TotalHours >= 1 ? Methods.GetLocaleStringNoFormat(lang, "editAgeHours", (int)age.TotalHours)
            : Methods.GetLocaleStringNoFormat(lang, "editAgeMinutes", Math.Max(1, (int)age.TotalMinutes));
    }

    /// <summary>What the NSFW models made of the media a post was swapped into; None for a text edit.</summary>
    internal enum EditScan { None, Clean, Flagged, Unknown }

    /// <summary>Who edited, where the post was (<see cref="EditAudience"/>), the scan, and whether the text now points somewhere new.</summary>
    internal sealed record EditContext(bool Newcomer, int? MessagesSince, EditScan Scan, bool AddsLink);

    /// <summary>What <see cref="EditCheck.Decide"/> made of an edit; <see cref="Why"/> is kept in the evidence.</summary>
    internal sealed record EditDecision(bool Delete, bool Report, bool Watch, string Why);

    /// <summary>What an edit was: the sign, the types before and after a swap (null for a late edit), and how long after the post.</summary>
    internal sealed record EditFinding(string Sign, string From, string To, TimeSpan Age);
}
