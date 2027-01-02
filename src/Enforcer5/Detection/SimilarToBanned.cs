using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Detection.Ml;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Telegram.Bot.Types;

namespace Enforcer5.Detection
{
    /// <summary>
    /// <c>similar_to_banned</c> (design sections 3 and 9, build step 15; Daniel, 2026-11-05): a new member's message or image
    /// close to one that got someone removed.
    /// <list type="bullet">
    /// <item><b>What is compared with:</b> the vectors of the messages and files a ban, tempban, kick or delete was about (an
    /// admin's, or the bot's own about abuse), and each group's banned files (<see cref="BannedMedia"/>). A decision about
    /// abuse (spam, scams; the label's category) counts in every group, any other only in its own, so a group's own rules
    /// never make another group's talk look bad. Read from PostgreSQL into memory every <see cref="RefreshEvery"/>, at most
    /// <see cref="MaxReferences"/> of each kind, compared in memory.</item>
    /// <item><b>What is embedded:</b> in the pilot's groups (<see cref="DetectionPilot"/>), a sample of established members' texts
    /// (<see cref="NormalChat"/>), new members' texts of at least
    /// <see cref="MinLetters"/> letters and their images, and the message a decision was about (<see cref="Decided"/>). The
    /// vectors are kept (<c>message_embeddings</c>, <c>media_vectors</c>); the text and the image never are. So a model
    /// change starts the references over (Daniel: no text is kept to embed it again).</item>
    /// <item><b>Thresholds</b> from the evals (/workspace/scratch/infinity/eval, 2026-11-04): Harrier 270m flagged 0.1% of
    /// real chat at 0.834, still too many live, so 0.9 (2027-01-02); CLIP ViT-B/32 put re-posted variants at 0.70-0.99, and unrelated photos and previews in the groups up to
    /// 0.9 (2026-12-29).
    /// <see cref="SimilarityTuning"/> holds them; comparisons a little under are near misses.</item>
    /// <item><b>Modes</b> per group and kind (<see cref="AiModes"/>), watch by default: recorded as a trial, nothing done.
    /// Live is offered once the model passes its eval (<see cref="LiveAllowed"/>).</item>
    /// </list>
    /// Best effort: when the model service is down only the vectors are missing. Images only where a server for them is set
    /// (<see cref="Embeddings.ImagesEnabled"/>).
    /// </summary>
    internal static class SimilarToBanned
    {
        internal const int MinLetters = 20;
        internal const int MaxReferences = 10_000;

        /// <summary>How long a vector behind a decision is kept, anonymous after the group's retention.</summary>
        internal const int ReferenceDays = 730;

        /// <summary>How long an image's vector no decision or banned file points at is kept.</summary>
        internal const int ImageDays = 90;

        internal static TimeSpan RefreshEvery = TimeSpan.FromMinutes(10);

        /// <summary>Whether a group may set a model live: only once it passed its eval with Daniel (<c>MlLive=true</c>).</summary>
        internal static bool LiveAllowed
        {
            get
            {
                if (_liveAllowed is { } set) return set;
                try
                {
                    return string.Equals(RegHelper.GetRegValue("MlLive"), "true", StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception)
                {
                    // No configuration at all (a test host): not allowed.
                    return false;
                }
            }
            set => _liveAllowed = value;
        }

        private static bool? _liveAllowed;

        /// <summary>An image to embed: the file's id as labels and banned media know it, and what to download for it.</summary>
        internal sealed record PickedImage(string Key, string FileId, string Kind, string MimeType);

        // ------------------------------------------------------------------ which image (pure)

        /// <summary>
        /// The image of <paramref name="message"/> to embed, by the file's id (<see cref="MessageFingerprint.MediaIdOf"/>):
        /// a photo's size closest above 320 pixels (CLIP looks at 224), an image sent as a file (or its preview when large),
        /// and the preview of a GIF, video or round video. Null for anything else.
        /// <para>
        /// Never a sticker (Daniel, 2026-12-29): CLIP finds most stickers alike (41% of unrelated pairs at 0.65 or more, some
        /// above 0.95), so one removed sticker had harmless ones reported. The same sticker is <see cref="BannedMedia"/>'s.
        /// </para>
        /// </summary>
        internal static PickedImage Pick(Message message)
        {
            if (message == null) return null;
            var key = MessageFingerprint.MediaIdOf(message);
            if (key == null) return null;
            if (message.Photo is { Length: > 0 } sizes)
            {
                var size = sizes.Where(p => Math.Max(p.Width, p.Height) >= 320).OrderBy(p => p.Width * p.Height).FirstOrDefault()
                           ?? sizes.OrderByDescending(p => p.Width * p.Height).First();
                return new PickedImage(key, size.FileId, "photo", "image/jpeg");
            }
            if (message.Document is { } document && document.MimeType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            {
                if (document.FileSize is null or <= Embeddings.MaxImageBytes) return new PickedImage(key, document.FileId, "photo", document.MimeType);
                return document.Thumbnail is { } small ? new PickedImage(key, small.FileId, "thumbnail", "image/jpeg") : null;
            }
            var thumbnail = message.Animation?.Thumbnail ?? message.Video?.Thumbnail ?? message.VideoNote?.Thumbnail;
            return thumbnail != null ? new PickedImage(key, thumbnail.FileId, "thumbnail", "image/jpeg") : null;
        }

        /// <summary>The text of a message worth embedding (text or caption of <see cref="MinLetters"/> letters); null for none.</summary>
        internal static string TextOf(Message message)
        {
            var text = message?.Text ?? message?.Caption;
            return MessageFingerprint.Normalize(text).Length >= MinLetters ? text : null;
        }

        /// <summary>A group's mode for texts or images, live only while allowed.</summary>
        private static string Mode(string stored) => stored == AiModes.Live && !LiveAllowed ? AiModes.Watch : stored;

        // ------------------------------------------------------------------ new members' posts

        /// <summary>A group message or edit, on the moderation path. Never waits.</summary>
        internal static void OnMessage(MessageContext ctx)
        {
            try
            {
                if (!Embeddings.Enabled) return;
                var message = ctx.Message;
                if (!ctx.IsGroup || ctx.Watched || message.SenderChat != null || message.From == null || message.From.IsBot) return;
                if (message.NewChatMembers != null || message.LeftChatMember != null) return;
                if (!DetectionPilot.Includes(ctx.ChatId)) return;
                var engine = (ctx.Policy ?? DetectionSettings.For(ctx.ChatId)).Engine;
                var textMode = Mode(engine.TextSimilarity);
                var imageMode = Mode(engine.ImageSimilarity);
                var text = textMode != AiModes.Off ? TextOf(message) : null;
                var image = imageMode != AiModes.Off && Embeddings.ImagesEnabled ? Pick(message) : null;
                if (text == null && image == null) return;
                if (AdminDirectory.IsKnownAdmin(ctx.ChatId, ctx.UserId)) return;
                var chatId = ctx.ChatId;
                var userId = ctx.UserId;
                Bot.Dispatch(() => CheckAsync(chatId, userId, message, text, textMode, image, imageMode), "SimilarToBanned");
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Similar to banned in {ctx.ChatId}");
            }
        }

        private static async Task CheckAsync(long chatId, long userId, Message message, string text, string textMode, PickedImage image,
            string imageMode)
        {
            try
            {
                // New members only. Of established ones a small sample, as what ordinary talk looks like (NormalChat).
                var trust = await MemberTrust.OfAsync(chatId, userId);
                if (trust is TrustLevel.Established or TrustLevel.Approved && text != null) await NormalChat.SampleAsync(chatId, userId, message, text);
                if (trust != TrustLevel.New) return;
                var client = Embeddings.Client;
                if (client == null) return;
                await EnsureLoadedAsync();
                if (text != null)
                {
                    var vector = await Embeddings.AwaitAsync(Embeddings.TextAsync(text));
                    if (vector != null)
                    {
                        await SaveAsync(chatId, userId, message.MessageId, client.TextModel, "newcomer", vector);
                        await CompareAsync(chatId, userId, message, "text", client.TextModel, vector, null, textMode,
                            SimilarityTuning.EmbeddingText, SimilarityTuning.EmbeddingTextNear);
                    }
                }
                // A file banned here is the banned_media sign's, which deletes it; a copy of it is this one's.
                if (image != null && BannedMedia.Contains(chatId, image.Key) != true)
                {
                    var vector = await Embeddings.AwaitAsync(Embeddings.ImageAsync(image.Key, image.FileId, image.Kind, image.MimeType));
                    if (vector != null)
                        await CompareAsync(chatId, userId, message, "image", client.ImageModel, vector, image.Key, imageMode,
                            SimilarityTuning.EmbeddingImage, SimilarityTuning.EmbeddingImageNear);
                }
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Similar to banned: the message {message.MessageId} of {userId} in {chatId}");
            }
        }

        /// <summary>The closest reference this group compares with; null when there is none.</summary>
        internal static (EmbeddingReference Reference, double Similarity)? Closest(IReadOnlyList<EmbeddingReference> references,
            long chatId, float[] vector, string ownFile, IReadOnlySet<(long Chat, string Kind, string Ref)> ignored = null)
        {
            EmbeddingReference best = null;
            var score = double.MinValue;
            foreach (var (reference, similarity) in Compared(references, chatId, vector, ownFile, ignored))
            {
                if (similarity > score)
                {
                    score = similarity;
                    best = reference;
                }
            }
            return best == null ? null : (best, score);
        }

        /// <summary>Every reference this group compares with, and how alike it is.</summary>
        private static IEnumerable<(EmbeddingReference Reference, double Similarity)> Compared(IReadOnlyList<EmbeddingReference> references,
            long chatId, float[] vector, string ownFile, IReadOnlySet<(long Chat, string Kind, string Ref)> ignored)
        {
            foreach (var reference in references)
            {
                if (!reference.Global && reference.ChatId != chatId) continue;
                // The same file banned in this group is the banned_media sign's.
                if (ownFile != null && reference.Ref == ownFile && reference.ChatId == chatId) continue;
                if (IsIgnored(ignored, chatId, reference.Kind, reference.Ref, reference.ChatId)) continue;
                yield return (reference, Vectors.Cosine(vector, reference.Vector));
            }
        }

        /// <summary>
        /// Whether the source is one <paramref name="chatId"/> ignores (<see cref="IgnoreAsync"/>), or the group it was removed in,
        /// which decides for every group.
        /// </summary>
        internal static bool IsIgnored(IReadOnlySet<(long Chat, string Kind, string Ref)> ignored, long chatId, string kind, string reference,
            long removedIn) =>
            ignored is { Count: > 0 } && (ignored.Contains((chatId, kind, reference)) || ignored.Contains((removedIn, kind, reference)));

        private static async Task CompareAsync(long chatId, long userId, Message message, string kind, string model, float[] vector,
            string ownFile, string mode, double threshold, double near)
        {
            IReadOnlyList<EmbeddingReference> references;
            IReadOnlySet<(long, string, string)> ignored;
            lock (Lock)
            {
                references = kind == "text" ? _texts : _images;
                ignored = _ignored;
            }
            if (Closest(references, chatId, vector, ownFile, ignored) is not { } closest) return;
            var (reference, similarity) = closest;
            var here = reference.ChatId == chatId;
            // What ordinary talk here makes of it: only recorded (NormalChat).
            var normal = kind == "text" && similarity >= NormalChat.From
                ? await NormalChat.DescribeAsync(chatId, model, vector,
                    Compared(references, chatId, vector, ownFile, ignored).OrderByDescending(c => c.Similarity))
                : null;
            if (similarity < threshold)
            {
                if (similarity >= near)
                    NearMisses.Add(chatId, userId, SignCatalog.SimilarToBanned.Name, similarity, threshold,
                        new { kind, model, here, normal });
                return;
            }
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var percent = Math.Round(similarity * 100).ToString(CultureInfo.InvariantCulture) + "%";
            await DetectionEngine.HitAsync(chatId, userId, message, new SignHit(SignCatalog.SimilarToBanned.Name,
                JsonSerializer.Serialize(new
                {
                    kind, model, similarity = Math.Round(similarity, 3), here, reference = reference.Ref, reference_chat = reference.ChatId,
                    reference_message = reference.MessageId, ai_mode = mode, normal
                }))
            {
                Similarity = similarity,
                Trial = mode != AiModes.Live,
                Detail = Methods.GetLocaleString(lang, LineKey(kind), percent,
                    Methods.GetLocaleString(lang, here ? "similarHere" : "similarElsewhere")),
                DetailLink = LinkTo(chatId, reference.ChatId, reference.MessageId)
            });
        }

        /// <summary>A link to the removed message, for this group's admins; null for another group's (they cannot open it, and need not know which).</summary>
        internal static string LinkTo(long chatId, long removedIn, long? messageId) =>
            removedIn == chatId && messageId is { } id && Methods.GetChatMessageLink(chatId, id.ToString()) is { Length: > 0 } link ? link : null;

        private static string LineKey(string kind) => kind == "image" ? "similarImageLine" : "similarTextLine";

        internal static async Task SaveAsync(long chatId, long userId, long messageId, string model, string purpose, float[] vector)
        {
            if (!await Embeddings.StorageAsync()) return;
            var row = new MessageEmbeddingRow(chatId, userId, messageId, model, purpose, vector, new DateTimeOffset(Clock.UtcNow, TimeSpan.Zero));
            HistoryWriter.Enqueue(() => Repositories.Embeddings.SaveMessageAsync(row), $"Saving the vector of the message {messageId} in {chatId}");
        }

        // ------------------------------------------------------------------ decisions

        /// <summary>
        /// A ban, tempban, kick or delete about <paramref name="about"/> (<see cref="Decisions"/>): its text and image are
        /// embedded and kept, so the next one like it is seen. Whether it counts, and where, is the label's (read with the
        /// references). Nothing for a group outside the pilot, or one that turned the kind off. Never waits.
        /// </summary>
        internal static void Decided(long chatId, long userId, Message about)
        {
            try
            {
                if (!Embeddings.Enabled || about == null || chatId > 0 || !DetectionPilot.Includes(chatId)) return;
                var engine = DetectionSettings.For(chatId).Engine;
                var text = Mode(engine.TextSimilarity) != AiModes.Off ? TextOf(about) : null;
                var image = Mode(engine.ImageSimilarity) != AiModes.Off && Embeddings.ImagesEnabled ? Pick(about) : null;
                if (text == null && image == null) return;
                Bot.Dispatch(async () =>
                {
                    try
                    {
                        var client = Embeddings.Client;
                        if (client == null || !await Embeddings.StorageAsync()) return;
                        if (text != null && await Embeddings.AwaitAsync(Embeddings.TextAsync(text)) is { } vector)
                            await SaveAsync(chatId, userId, about.MessageId, client.TextModel, "decision", vector);
                        // Kept by the queue itself (media_vectors), by the file's id.
                        if (image != null) await Embeddings.AwaitAsync(Embeddings.ImageAsync(image.Key, image.FileId, image.Kind, image.MimeType));
                    }
                    catch (Exception e)
                    {
                        ErrorReporter.Report(e, $"Embedding what the decision about {userId} in {chatId} was about");
                    }
                }, "SimilarToBanned.Decided");
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Embedding what the decision about {userId} in {chatId} was about");
            }
        }

        /// <summary>An admin banned the file in <paramref name="message"/> with /block: its image is embedded and kept.</summary>
        internal static void FileBanned(long chatId, Message message)
        {
            try
            {
                if (!Embeddings.ImagesEnabled || !DetectionPilot.Includes(chatId)) return;
                if (Mode(DetectionSettings.For(chatId).Engine.ImageSimilarity) == AiModes.Off) return;
                if (Pick(message) is not { } image) return;
                Bot.Dispatch(async () =>
                {
                    if (await Embeddings.StorageAsync())
                        await Embeddings.AwaitAsync(Embeddings.ImageAsync(image.Key, image.FileId, image.Kind, image.MimeType));
                }, "SimilarToBanned.FileBanned");
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Embedding a file banned in {chatId}");
            }
        }

        // ------------------------------------------------------------------ ignoring a source

        /// <summary>Sources this alike are the same post, removed more than once: ignored together.</summary>
        private const double SamePost = 0.999;

        /// <summary>
        /// Ignore source on a report (Daniel, 2026-12-29): what the member's posts were like was not bad. Nothing is compared with
        /// it in this group any more, nor in any other when it was removed here, and a file banned here is no longer. What
        /// happened to whoever posted it stands. False when the report's sources are not known. The other edition follows
        /// within <see cref="RefreshEvery"/>.
        /// </summary>
        internal static async Task<bool> IgnoreAsync(long chatId, long userId, DateTimeOffset from, DateTimeOffset to, long actor)
        {
            await DetectionRecorder.FlushAsync(); // detections are written once a minute
            var sources = (await Repositories.DetectionLog.SimilarSourcesAsync(chatId, userId, from, to)).ToList();
            if (sources.Count == 0) return false;
            await EnsureLoadedAsync();
            List<EmbeddingReference> compared;
            lock (Lock) compared = _texts.Concat(_images).Where(r => r.Global || r.ChatId == chatId).ToList();
            var found = compared.Where(r => sources.Any(s => s.Kind == r.Kind && s.Ref == r.Ref)).ToList();
            sources.AddRange(compared.Where(r => found.Any(f => f.Kind == r.Kind && Vectors.Cosine(f.Vector, r.Vector) >= SamePost))
                .Select(r => new SimilarSource(r.Kind, r.Ref, r.ChatId)));
            sources = sources.DistinctBy(s => (s.Kind, s.Ref)).ToList();
            await Repositories.AllowedContent.IgnoreSourcesAsync(chatId, sources, actor, new DateTimeOffset(Clock.UtcNow, TimeSpan.Zero));
            AddIgnored(sources.Select(s => (chatId, s.Kind, s.Ref)));
            foreach (var file in sources.Where(s => s.Kind == "image")) BannedMedia.Remove(chatId, file.Ref);
            return true;
        }

        // A new set each time: comparisons read theirs outside the lock. Only ever added to, so a read of the references that
        // began before an admin's press does not lose it.
        private static void AddIgnored(IEnumerable<(long, string, string)> ignored)
        {
            lock (Lock) _ignored = new HashSet<(long, string, string)>(_ignored.Concat(ignored));
        }

        // ------------------------------------------------------------------ the references

        private static readonly object Lock = new();
        private static IReadOnlyList<EmbeddingReference> _texts = Array.Empty<EmbeddingReference>();
        private static IReadOnlyList<EmbeddingReference> _images = Array.Empty<EmbeddingReference>();
        private static IReadOnlySet<(long Chat, string Kind, string Ref)> _ignored = new HashSet<(long, string, string)>();
        private static DateTime _freshUntil;
        private static Task _loading;
        private static bool _seeded;

        /// <summary>The text references in memory, for /simtest.</summary>
        internal static IReadOnlyList<EmbeddingReference> TextReferences
        {
            get { lock (Lock) return _texts; }
        }

        /// <summary>The references in memory, for /simtest and tests.</summary>
        internal static (int Texts, int Images) Counts
        {
            get { lock (Lock) return (_texts.Count, _images.Count); }
        }

        /// <summary>
        /// Reads the references when they were never read or are older than <see cref="RefreshEvery"/>; every comparison
        /// waits for the one read (off the message path), so a decision counts within <see cref="RefreshEvery"/>.
        /// </summary>
        internal static Task EnsureLoadedAsync()
        {
            lock (Lock)
            {
                if (_loading != null) return _loading;
                if (_freshUntil > Clock.UtcNow) return Task.CompletedTask;
                _loading = LoadAsync();
                var loading = _loading;
                Bot.Dispatch(() => loading, "SimilarToBanned.Load"); // dispatched work, so the harness waits for it
                return loading;
            }
        }

        private static async Task LoadAsync()
        {
            try
            {
                var client = Embeddings.Client;
                if (client != null && await Embeddings.StorageAsync())
                {
                    if (!_seeded)
                    {
                        _seeded = true;
                        await SeedAsync(client);
                    }
                    var all = await Repositories.Embeddings.ReferencesAsync(client.TextModel, client.ImageModel,
                        new DateTimeOffset(Clock.UtcNow, TimeSpan.Zero) - TimeSpan.FromDays(ReferenceDays), MaxReferences);
                    AddIgnored(await Repositories.AllowedContent.IgnoredSourcesAsync());
                    lock (Lock)
                    {
                        _texts = all.Where(r => r.Kind == "text" && r.Vector is { Length: > 0 }).ToList();
                        _images = all.Where(r => r.Kind == "image" && r.Vector is { Length: > 0 }).ToList();
                    }
                }
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Reading the messages and files that got someone removed");
            }
            finally
            {
                lock (Lock)
                {
                    _freshUntil = Clock.UtcNow + RefreshEvery;
                    _loading = null;
                }
            }
        }

        /// <summary>
        /// Once per start, before the first read of the references: the removed messages whose text is still kept for the reports
        /// (<c>detections.message_text</c>) but that have no vector yet are embedded as references (Daniel, 2026-12-09: the
        /// service was never switched on until then, so a month of removals had taught it nothing). Only the vector is added; the
        /// text was kept anyway. Later starts find nothing new or only what the service missed.
        /// </summary>
        private static async Task SeedAsync(IMlClient client)
        {
            try
            {
                var now = new DateTimeOffset(Clock.UtcNow, TimeSpan.Zero);
                var texts = await Repositories.Embeddings.SeedTextsAsync(client.TextModel, now - TimeSpan.FromDays(ReferenceDays));
                var embedded = 0;
                foreach (var seed in texts)
                {
                    if (MessageFingerprint.Normalize(seed.Text).Length < MinLetters) continue;
                    if (await Embeddings.AwaitAsync(Embeddings.TextAsync(seed.Text)) is not { } vector) continue;
                    await Repositories.Embeddings.SaveMessageAsync(new MessageEmbeddingRow(seed.ChatId, seed.UserId, seed.MessageId,
                        client.TextModel, "decision", vector, now));
                    embedded++;
                }
                if (texts.Count > 0) LogHelper.Info($"similar_to_banned: {embedded} of {texts.Count} removed messages with kept text embedded.");
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Embedding the removed messages whose text is kept");
            }
        }

        /// <summary>The next comparison reads the references again (tests, and /simtest after a decision).</summary>
        internal static void Reload()
        {
            lock (Lock) _freshUntil = default;
        }

        internal static void ResetForTests()
        {
            lock (Lock)
            {
                _texts = Array.Empty<EmbeddingReference>();
                _images = Array.Empty<EmbeddingReference>();
                _ignored = new HashSet<(long, string, string)>();
                _freshUntil = default;
                _loading = null;
                _seeded = false;
                _liveAllowed = null;
                RefreshEvery = TimeSpan.FromMinutes(10);
            }
        }
    }
}
