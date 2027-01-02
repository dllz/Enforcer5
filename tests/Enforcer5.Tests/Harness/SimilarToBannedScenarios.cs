using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Detection;
using Enforcer5.Detection.Ml;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// similar_to_banned (build step 15): new members' messages and images compared, by the model service's vectors, with the
    /// ones that got someone removed. The service is a stand-in (<see cref="FakeModels"/>) that maps words to fixed vectors.
    /// Needs the test database with pgvector (subprod has it).
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [TestCategory("Detection")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class SimilarToBannedScenarios
    {
        /// <summary>
        /// Texts and images by the first word of <see cref="Topics"/> they contain: "airdrop" and "giveaway" are 0.92 alike
        /// (a reworded scam), "almost" 0.85 to "airdrop" (a near miss), "game" and "match" 0.92, an "edited" poster 0.95 to the
        /// "poster" and a "redrawn" one 0.80 (a near miss); anything else stands alone.
        /// </summary>
        private sealed class FakeModels : IMlClient
        {
            private static readonly (string Word, float[] Vector)[] Topics =
            {
                ("airdrop", new[] { 1f, 0, 0, 0, 0 }),
                ("giveaway", new[] { 0.92f, 0.39192f, 0, 0, 0 }),
                ("almost", new[] { 0.85f, 0, 0.52678f, 0, 0 }),
                ("game", new[] { 0, 0, 0, 1f, 0 }),
                ("match", new[] { 0, 0.39192f, 0, 0.92f, 0 }),
                ("edited", new[] { 0.95f, 0.31225f, 0, 0, 0 }),
                ("redrawn", new[] { 0.8f, 0.6f, 0, 0, 0 }),
                ("poster", new[] { 1f, 0, 0, 0, 0 })
            };

            internal readonly List<string> Texts = new();
            internal int Images;
            internal bool Down;
            internal bool ImagesDown;
            internal bool ImageServer = true;

            public bool HasImages => ImageServer;

            public string TextModel => "fake-text";
            public string ImageModel => "fake-image";

            private static float[] Of(string content) =>
                Topics.FirstOrDefault(t => content.Contains(t.Word, StringComparison.OrdinalIgnoreCase)).Vector ?? new[] { 0, 0, 0, 0, 1f };

            public Task<float[][]> EmbedTextsAsync(IReadOnlyList<string> texts, CancellationToken cancel)
            {
                if (Down) throw new System.Net.Http.HttpRequestException("Infinity answered 503: down");
                Texts.AddRange(texts);
                return Task.FromResult(texts.Select(Of).ToArray());
            }

            public Task<float[][]> EmbedImagesAsync(IReadOnlyList<MlImage> images, CancellationToken cancel)
            {
                if (Down || ImagesDown) throw new System.Net.Http.HttpRequestException("Infinity answered 503: down");
                Images += images.Count;
                return Task.FromResult(images.Select(i => Of(Encoding.UTF8.GetString(i.Bytes))).ToArray());
            }
        }

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static async Task<(HarnessChat Chat, FakeModels Models)> StartAsync()
        {
            var chat = await HarnessChat.StartAsync();
            var models = new FakeModels();
            Embeddings.Client = models;
            return (chat, models);
        }

        private static HarnessUser Established(HarnessChat chat, string name)
        {
            var user = chat.Add(name);
            chat.Hashes[$"{chat.ChatId}:users:{user.Id}", "msgs"] = "5000";
            return user;
        }

        private static async Task<(long User, string Mode, double Similarity, string Kind)[]> Hits(HarnessChat chat)
        {
            await chat.SettleAsync();
            await DetectionRecorder.FlushAsync();
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<(long, string, double, string)>(@"
SELECT a.telegram_user_id, d.mode, d.similarity, d.evidence ->> 'kind' FROM detections d JOIN telegram_accounts a ON a.account_id = d.account_id
WHERE d.sign = 'similar_to_banned' ORDER BY d.detection_id")).ToArray();
        }

        private static async Task<string[]> Vectors(HarnessChat chat)
        {
            await chat.SettleAsync();
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<string>(@"
SELECT a.telegram_user_id || ':' || e.purpose || ':' || e.model || ':' || array_length(e.embedding::real[], 1)
FROM message_embeddings e JOIN telegram_accounts a ON a.account_id = e.account_id ORDER BY e.embedding_id")).ToArray();
        }

        private static Message Sticker(HarnessChat chat, HarnessUser from, string uniqueId)
        {
            var message = chat.Text(from, "");
            message.Text = null;
            message.Sticker = new Sticker { FileId = "file-" + uniqueId, FileUniqueId = uniqueId, Width = 512, Height = 512 };
            return message;
        }

        private static Message Photo(HarnessChat chat, HarnessUser from, string uniqueId, string content)
        {
            chat.Files.Add("small-" + uniqueId, Encoding.UTF8.GetBytes(content));
            var message = chat.Photo(from, uniqueId);
            message.Photo = new[]
            {
                new PhotoSize { FileId = "small-" + uniqueId, FileUniqueId = "s-" + uniqueId, Width = 320, Height = 320 },
                new PhotoSize { FileId = "large-" + uniqueId, FileUniqueId = uniqueId, Width = 1280, Height = 1280 }
            };
            return message;
        }

        [TestMethod]
        public async Task AScamReworded_ByANewMember_IsWatched_AfterAnAdminBannedTheFirst_AndANearMissIsKept()
        {
            var (chat, models) = await StartAsync();
            await using var _ = chat;
            var admin = chat.Add("Admin", MemberState.Administrator);
            var spammer = chat.Add("Spammer");
            var spam = await chat.SendAsync(spammer, "Claim the airdrop at my channel right now friends");
            await chat.SendAsync(admin, "/ban spam", replyTo: spam);
            await chat.AdvanceAsync(SimilarToBanned.RefreshEvery + TimeSpan.FromMinutes(1));

            var newcomer = chat.Add("Newcomer");
            var regular = Established(chat, "Regular");
            var other = chat.Add("Other");
            var reworded = await chat.SendAsync(newcomer, "The giveaway is live, tokens for everyone who writes me");
            await chat.SendAsync(regular, "The giveaway is live, tokens for everyone who writes me again");
            await chat.SendAsync(other, "This is almost the same kind of thing, write me");
            await chat.SendAsync(newcomer, "hi all"); // too short to compare

            var hits = await Hits(chat);
            Assert.AreEqual(1, hits.Length, string.Join(", ", hits));
            Assert.AreEqual((newcomer.Id, "trial", "text"), (hits[0].User, hits[0].Mode, hits[0].Kind), "watching: recorded as a trial");
            Assert.AreEqual(0.92, hits[0].Similarity, 0.001);
            Assert.IsTrue(chat.Telegram.MessagesFrom(chat.ChatId, newcomer.Id).Contains(reworded.MessageId), "nothing done while watching");
            Assert.IsFalse(chat.Telegram.SentMessages.Any(m => m.Chat.Id == admin.Id && m.Text?.StartsWith("🛡") == true), "nor reported");
            Assert.AreEqual(1, models.Texts.Count(t => t.EndsWith("again")), "an established member's text only as a sample of ordinary talk");

            CollectionAssert.AreEqual(new[]
            {
                $"{spammer.Id}:decision:fake-text:5", $"{newcomer.Id}:newcomer:fake-text:5", $"{regular.Id}:normal:fake-text:5", $"{other.Id}:newcomer:fake-text:5"
            }, await Vectors(chat), "the spam was embedded as a newcomer's first, then marked the decision's; never any text");
            await using var connection = await chat.Database.OpenConnectionAsync();
            var near = await connection.QuerySingleAsync<(double, string)>(
                "SELECT similarity, evidence ->> 'kind' FROM detection_near_misses WHERE sign = 'similar_to_banned'");
            Assert.AreEqual((0.85, "text"), (Math.Round(near.Item1, 3), near.Item2));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Live_CountsLikeAnySign_AndARemovalForAGroupsOwnRule_CountsOnlyThere()
        {
            var (chat, _) = await StartAsync();
            await using var __ = chat;
            SimilarToBanned.LiveAllowed = true;
            var other = chat.Group(-1009999);
            await chat.ChangeSettingsAsync(p => p with { Engine = p.Engine with { AiText = AiModes.Live } });
            await other.ChangeSettingsAsync(p => p with { Engine = p.Engine with { AiText = AiModes.Live } });
            var admin = chat.Add("Admin", MemberState.Administrator);
            var talker = chat.Add("Talker");
            var offTopic = await chat.SendAsync(talker, "Anyone wants to play the game tonight with us here");
            await chat.SendAsync(admin, "/kick off topic", replyTo: offTopic); // not abuse: this group's own rule
            await chat.AdvanceAsync(SimilarToBanned.RefreshEvery + TimeSpan.FromMinutes(1));

            var here = chat.Add("Here");
            var there = other.Add("There");
            await chat.SendAsync(here, "Who is up for a match tonight, write me please");
            await other.SendAsync(there, "Who is up for a match tonight, write me please");

            var hits = await Hits(chat);
            Assert.AreEqual(1, hits.Length, string.Join(", ", hits));
            Assert.AreEqual(here.Id, hits[0].User, "not in the other group");
            Assert.AreEqual("observe", hits[0].Mode, "live: a sign like any other, so observed while the group's first weeks last");
            Assert.AreEqual(2, MemberScores.Of(chat.ChatId, here.Id), "it counts towards the score");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AnEditedCopyOfABannedImage_IsWatched_AndAnUnrelatedOneIsNot()
        {
            var (chat, models) = await StartAsync();
            await using var _ = chat;
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var poster = await chat.PostAsync(Photo(chat, member, "ad", "poster"));
            await chat.SendAsync(admin, "/block", replyTo: poster);
            await chat.AdvanceAsync(SimilarToBanned.RefreshEvery + TimeSpan.FromMinutes(1));

            var newcomer = chat.Add("Newcomer");
            await chat.PostAsync(Photo(chat, newcomer, "ad2", "poster edited"));
            await chat.PostAsync(Photo(chat, newcomer, "cat", "a cat"));
            await chat.PostAsync(Photo(chat, chat.Add("Artist"), "ad3", "poster redrawn"));

            var hits = await Hits(chat);
            Assert.AreEqual(1, hits.Length, string.Join(", ", hits));
            Assert.AreEqual((newcomer.Id, "trial", "image"), (hits[0].User, hits[0].Mode, hits[0].Kind));
            Assert.AreEqual(0.95, hits[0].Similarity, 0.001, "the redrawn one, at 0.80, is only a near miss");
            await using var connection = await chat.Database.OpenConnectionAsync();
            CollectionAssert.AreEquivalent(new[] { "ad", "ad2", "ad3", "cat" },
                (await connection.QueryAsync<string>("SELECT media_unique_id FROM media_vectors WHERE model = 'fake-image'")).ToArray(),
                "by the file's id, as banned media knows it, from the small size (the large one cannot be downloaded here)");
            Assert.AreEqual(4, models.Images);

            // The same file again costs nothing.
            await chat.PostAsync(Photo(chat, chat.Add("Another"), "cat", "a cat"));
            await chat.SettleAsync();
            Assert.AreEqual(4, models.Images);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Stickers_AreNeverSent_AndTheVectorsOfThoseRemovedBefore_AreNotComparedWith()
        {
            // Daniel, 2026-12-29: one sleepy cat, kicked over, had every other sticker reported.
            var (chat, models) = await StartAsync();
            await using var _ = chat;
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var posted = await chat.PostAsync(Sticker(chat, member, "cat-sticker"));
            await chat.SendAsync(admin, "/block", replyTo: posted);
            await chat.SettleAsync();
            Assert.AreEqual(0, models.Images);
            await Data.Repositories.Embeddings.SaveMediaAsync("cat-sticker", models.ImageModel, "sticker", new[] { 1f, 0, 0, 0, 0 },
                    chat.Clock.GetUtcNow());
            await chat.AdvanceAsync(SimilarToBanned.RefreshEvery + TimeSpan.FromMinutes(1));

            await chat.PostAsync(Photo(chat, chat.Add("Newcomer"), "ad", "poster")); // the vector the stored sticker has
            Assert.AreEqual(0, (await Hits(chat)).Length);
            Assert.AreEqual(0, SimilarToBanned.Counts.Images);
            AssertNoErrors(chat);
        }

        private static Message WithLink(HarnessChat chat, HarnessUser from, string text)
        {
            var message = chat.Text(from, text);
            var at = text.IndexOf("https://", StringComparison.Ordinal);
            message.Entities = new[] { new MessageEntity { Type = Telegram.Bot.Types.Enums.MessageEntityType.Url, Offset = at, Length = text.IndexOf(' ', at) - at } };
            return message;
        }

        private static Message[] ReportsTo(HarnessChat chat, long to) =>
            chat.Telegram.SentMessages.Where(m => m.Chat.Id == to && m.Text?.StartsWith("🛡") == true).ToArray();

        private static Task SetEngine(HarnessChat chat, int reportAt) =>
            chat.ChangeSettingsAsync(p => p with
            {
                Engine = p.Engine with { ObserveUntil = chat.Clock.GetUtcNow().AddMinutes(-1), ReportAt = reportAt }
            });

        [TestMethod]
        public async Task ABan_FromADetectionReport_TeachesIt_AndOnceLiveIsAllowed_AMatchReportsOnItsOwn_WithoutDeleting()
        {
            // Daniel, 2026-12-09: a ban pressed on a report has no message of its own, so it taught nothing; and live means a report.
            var (chat, _) = await StartAsync();
            await using var __ = chat;
            SimilarToBanned.LiveAllowed = true;
            Assert.AreEqual(AiModes.Live, DetectionSettings.For(chat.ChatId).Engine.TextSimilarity, "live by default once allowed");
            await SetEngine(chat, reportAt: 2);
            var admin = chat.Add("Admin", MemberState.Administrator);
            var spammer = chat.Add("Spammer");
            await chat.PostAsync(WithLink(chat, spammer, "Claim the airdrop at https://shop.example right now friends"));
            var report = ReportsTo(chat, admin.Id).Single();
            await chat.PressDataAsync(admin, report, report.ReplyMarkup.InlineKeyboard.SelectMany(r => r)
                .Single(b => b.CallbackData?.EndsWith(":ban") == true).CallbackData);
            await using (var connection = await chat.Database.OpenConnectionAsync())
                Assert.IsNull(await connection.QuerySingleAsync<long?>("SELECT message_id FROM member_labels WHERE label = 'bad'"),
                    "a report's ban has no message of its own");

            await SetEngine(chat, reportAt: 10); // so only the sign itself can report
            await chat.AdvanceAsync(SimilarToBanned.RefreshEvery + TimeSpan.FromMinutes(1));
            var newcomer = chat.Add("Newcomer");
            var reworded = await chat.SendAsync(newcomer, "The giveaway is live, tokens for everyone who writes me");

            var hits = await Hits(chat);
            Assert.AreEqual(1, hits.Length, string.Join(", ", hits));
            Assert.AreEqual((newcomer.Id, "live", "text"), (hits[0].User, hits[0].Mode, hits[0].Kind));
            Assert.AreEqual(1, SimilarToBanned.Counts.Texts, "the reported message is a reference");
            Assert.AreEqual(2, ReportsTo(chat, admin.Id).Length, "reported on its own, below the group's report level");
            Assert.IsFalse(chat.Telegram.WasDeleted(chat.ChatId, reworded.MessageId), "never deleted");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ABan_FromAReport_TeachesOnlyWhatWasReported_NotAMessageThatOnlyScored_NorOneLikeAnother()
        {
            // Daniel, 2027-01-02: a message that only scored became a reason to flag others.
            var (chat, _) = await StartAsync();
            await using var __ = chat;
            await SetEngine(chat, reportAt: 4);
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            await chat.PostAsync(WithLink(chat, member, "Play the game with us at https://game.example every single night"));
            await chat.SettleAsync();
            Assert.AreEqual(0, ReportsTo(chat, admin.Id).Length, "the link only scored");

            // The same as another new member's, which reports; that sign only says it is like another message.
            const string same = "Good morning everyone here, how are you all doing today";
            await chat.SendAsync(chat.Add("Other"), same);
            await chat.SendAsync(member, same);
            await chat.SettleAsync();
            var report = ReportsTo(chat, admin.Id).Last(r => Button(r, "ban")?.CallbackData.Contains(member.Id.ToString()) == true);
            await chat.PressDataAsync(admin, report, Button(report, "ban").CallbackData);
            await chat.SettleAsync();
            await DetectionRecorder.FlushAsync();

            SimilarToBanned.Reload();
            await SimilarToBanned.EnsureLoadedAsync();
            Assert.AreEqual(0, SimilarToBanned.Counts.Texts);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task OrdinaryTalk_IsSampled_AndAMatchWithARemovedMessageLikeIt_IsRecordedAsOrdinary_AndStillReported()
        {
            // Daniel, 2027-01-02: what everyone here says is no reason to flag anyone. Only recorded for now.
            var (chat, models) = await StartAsync();
            await using var __ = chat;
            SimilarToBanned.LiveAllowed = true;
            await SetEngine(chat, reportAt: 10);
            var admin = chat.Add("Admin", MemberState.Administrator);
            foreach (var text in new[] { "Kicked over a game we all wanted to play last night", "Claim the airdrop at my channel right now friends" })
                await chat.SendAsync(admin, "/ban spam", replyTo: await chat.SendAsync(chat.Add("Gone " + text[0]), text));

            var regular = Established(chat, "Regular");
            await chat.SendAsync(regular, "Anyone up for a game with the usual people tonight");
            await chat.SendAsync(regular, "The same member again within the hour about the game");
            await chat.SendAsync(Established(chat, "Second"), "Another member within the same minute about the game");
            await chat.AdvanceAsync(SimilarToBanned.RefreshEvery + TimeSpan.FromMinutes(1));
            Assert.AreEqual(1, (await Vectors(chat)).Count(v => v.Contains(":normal:")), "one a minute, one an hour per member");

            async Task<(string State, int Of)> Newest(string text)
            {
                await chat.SendAsync(chat.Add("Newcomer " + text[0]), text);
                await Hits(chat);
                await using var connection = await chat.Database.OpenConnectionAsync();
                return await connection.QueryFirstAsync<(string, int)>(@"
SELECT n ->> 'state', (n ->> 'of')::int FROM (SELECT detection_id, evidence -> 'normal' AS n FROM detections WHERE sign = 'similar_to_banned') d
ORDER BY detection_id DESC");
            }

            Assert.AreEqual(("few", 1), await Newest("Who is up for a match tonight, write me please"));
            NormalChat.Enough = 1;
            var before = ReportsTo(chat, admin.Id).Length;
            Assert.AreEqual(("ordinary", 1), await Newest("Looking for a match tonight, write me please"));
            Assert.AreEqual(before + 1, ReportsTo(chat, admin.Id).Length, "reported as before");
            Assert.AreEqual(("report", 1), await Newest("The giveaway is live, tokens for everyone who writes me"));
            AssertNoErrors(chat);
        }

        private static InlineKeyboardButton Button(Message report, string decision) =>
            report.ReplyMarkup?.InlineKeyboard.SelectMany(r => r).SingleOrDefault(b => b.CallbackData?.EndsWith(":" + decision) == true);

        private static Message Now(HarnessChat chat, Message sent) =>
            chat.Telegram.SentMessages.Last(m => m.Chat.Id == sent.Chat.Id && m.MessageId == sent.MessageId);

        private static async Task<int> HitsOf(HarnessChat chat, HarnessUser user) => (await Hits(chat)).Count(h => h.User == user.Id);

        /// <summary>Two live groups, and a spam poster and a spam text an admin of the first removed: bad in both.</summary>
        private static async Task<(HarnessChat Chat, HarnessChat Other, HarnessUser Admin, HarnessUser OtherAdmin, Message Poster, Message Text)> RemovedAsync()
        {
            var (chat, _) = await StartAsync();
            SimilarToBanned.LiveAllowed = true;
            var other = chat.Group(-1009999);
            await SetEngine(chat, reportAt: 10);
            await SetEngine(other, reportAt: 10);
            var admin = chat.Add("Admin", MemberState.Administrator);
            var otherAdmin = other.Add("Other admin", MemberState.Administrator);
            var poster = await chat.PostAsync(Photo(chat, chat.Add("Spammer"), "ad", "poster"));
            await chat.SendAsync(admin, "/ban spam", replyTo: poster);
            var text = await chat.SendAsync(chat.Add("Talker"), "Claim the airdrop at my channel right now friends");
            await chat.SendAsync(admin, "/ban spam", replyTo: text);
            await chat.AdvanceAsync(SimilarToBanned.RefreshEvery + TimeSpan.FromMinutes(1));
            return (chat, other, admin, otherAdmin, poster, text);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task TheReport_LinksToTheRemovedPost_AndIgnoreSource_AfterAFalseReport_StopsItEverywhere(bool image)
        {
            // Daniel, 2026-12-29.
            var (chat, other, admin, otherAdmin, poster, text) = await RemovedAsync();
            await using var _ = chat;
            var n = 0;
            Task<Message> PostLike(HarnessChat group, HarnessUser user) => image
                ? group.PostAsync(Photo(group, user, $"copy{n++}", "poster edited"))
                : group.SendAsync(user, $"The giveaway is live, tokens for everyone who writes me {(char)('a' + n++)}");

            var newcomer = chat.Add("Newcomer");
            await PostLike(chat, newcomer);
            await chat.SettleAsync();
            var report = ReportsTo(chat, admin.Id).Single();
            var link = Methods.GetChatMessageLink(chat.ChatId, (image ? poster : text).MessageId.ToString());
            StringAssert.Contains(report.Text, $"(<a href=\"{link}\">", "the detail links to what was removed");
            Assert.IsNull(Button(report, "ignore"), "only once it is a false report");

            await chat.PressDataAsync(admin, report, Button(report, "fine").CallbackData);
            await chat.SettleAsync();
            await PostLike(chat, chat.Add("Second"));
            Assert.AreEqual(2, (await Hits(chat)).Length, "a false report alone leaves the source as it was");

            await chat.CrashAndRestartAsync();
            SimilarToBanned.LiveAllowed = true;
            Embeddings.Client ??= new FakeModels();
            report = Now(chat, report);
            var ignore = Button(report, "ignore");
            Assert.IsNotNull(ignore);
            await chat.PressDataAsync(admin, report, ignore.CallbackData);
            await chat.SettleAsync();
            await HistoryWriter.FlushAsync();
            Assert.IsNull(Button(Now(chat, report), "ignore"), "done");
            StringAssert.Contains(Now(chat, report).Text, $"(<a href=\"{link}\">", "the link survives a restart");
            if (image)
                Assert.AreEqual(0, (await Data.Repositories.BannedMedia.ListAsync(chat.ChatId)).Count, "the file is no longer banned");

            var third = chat.Add("Third");
            var elsewhere = other.Add("Elsewhere");
            await PostLike(chat, third);
            await PostLike(other, elsewhere);
            Assert.AreEqual(0, await HitsOf(chat, third));
            Assert.AreEqual(0, await HitsOf(chat, elsewhere), "removed here, so nowhere");

            SimilarToBanned.ResetForTests(); // read back
            SimilarToBanned.LiveAllowed = true;
            var fourth = chat.Add("Fourth");
            await PostLike(chat, fourth);
            Assert.AreEqual(0, await HitsOf(chat, fourth), "also after a restart");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task IgnoreSource_OfAPostRemovedInAnotherGroup_CountsOnlyHere_AndThatGroupIsNotNamed()
        {
            var (chat, other, admin, otherAdmin, poster, _) = await RemovedAsync();
            await using var __ = chat;
            await other.PostAsync(Photo(other, other.Add("Newcomer"), "copy", "poster edited"));
            await chat.SettleAsync();
            var report = ReportsTo(chat, otherAdmin.Id).Single();
            var link = Methods.GetChatMessageLink(chat.ChatId, poster.MessageId.ToString());
            Assert.IsFalse(report.Text.Contains(link), report.Text);

            await other.PressDataAsync(otherAdmin, report, Button(report, "fine").CallbackData);
            await other.PressDataAsync(otherAdmin, report, Button(Now(chat, report), "ignore").CallbackData);
            await chat.SettleAsync();

            var there = other.Add("There");
            var here = chat.Add("Here");
            await other.PostAsync(Photo(other, there, "copy2", "poster edited"));
            await chat.PostAsync(Photo(chat, here, "copy3", "poster edited"));
            Assert.AreEqual(0, await HitsOf(chat, there), "ignored in the group that said so");
            Assert.AreEqual(1, await HitsOf(chat, here), "still bad where it was removed");
            Assert.AreEqual(true, BannedMedia.Contains(chat.ChatId, "ad"), "and its file still banned there");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task RemovedMessages_WhoseTextIsKept_AreEmbeddedOnce_WhenTheServiceComesOn()
        {
            // Daniel, 2026-12-09: the service was off for a month; what was removed meanwhile teaches it once it is on.
            var (chat, models) = await StartAsync();
            await using var __ = chat;
            Embeddings.Client = null;
            var admin = chat.Add("Admin", MemberState.Administrator);
            var spammer = chat.Add("Spammer");
            var spam = await chat.PostAsync(WithLink(chat, spammer, "Claim the airdrop at https://shop.example right now friends"));
            await chat.SendAsync(admin, "/ban spam", replyTo: spam);
            await chat.SettleAsync();
            await DetectionRecorder.FlushAsync();
            Assert.AreEqual(0, (await Vectors(chat)).Length, "off: nothing embedded");

            Embeddings.Client = models;
            SimilarToBanned.Reload();
            var newcomer = chat.Add("Newcomer");
            await chat.SendAsync(newcomer, "The giveaway is live, tokens for everyone who writes me");

            var hits = await Hits(chat);
            Assert.AreEqual(1, hits.Length, string.Join(", ", hits));
            Assert.AreEqual((newcomer.Id, "trial"), (hits[0].User, hits[0].Mode));
            CollectionAssert.Contains(await Vectors(chat), $"{spammer.Id}:decision:fake-text:5");
            var sent = models.Texts.Count;

            SimilarToBanned.ResetForTests(); // a restart: nothing new to embed
            await SimilarToBanned.EnsureLoadedAsync();
            Assert.AreEqual(sent, models.Texts.Count, "embedded once");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task WithoutAnImageServer_TextsWork_AndImagesAreNeitherSentNorOffered()
        {
            var (chat, models) = await StartAsync();
            await using var _ = chat;
            models.ImageServer = false;
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var scam = await chat.SendAsync(member, "Claim the airdrop at my channel right now friends");
            var poster = await chat.PostAsync(Photo(chat, member, "ad", "poster"));
            await chat.SendAsync(admin, "/ban scam", replyTo: scam);
            await chat.SendAsync(admin, "/block", replyTo: poster);
            await chat.AdvanceAsync(SimilarToBanned.RefreshEvery + TimeSpan.FromMinutes(1));

            var newcomer = chat.Add("Newcomer");
            await chat.SendAsync(newcomer, "The giveaway is live, tokens for everyone who writes me");
            await chat.PostAsync(Photo(chat, newcomer, "ad2", "poster edited"));

            var hits = await Hits(chat);
            Assert.AreEqual(1, hits.Length, string.Join(", ", hits));
            Assert.AreEqual((newcomer.Id, "text"), (hits[0].User, hits[0].Kind));
            Assert.AreEqual(0, models.Images, "no image is sent without a server for them");
            var lang = Methods.GetGroupLanguage(chat.ChatId).Doc;
            Assert.IsFalse(Commands.GenAiMenu(chat.ChatId, lang).InlineKeyboard.SelectMany(r => r)
                .Any(b => b.CallbackData == $"aitoggle:{chat.ChatId}:image"), "images not offered");
            StringAssert.Contains(Embeddings.Describe(), "images off (MlImageServiceUrl not set)");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheImageServerDown_NeverHoldsUpTexts()
        {
            var (chat, models) = await StartAsync();
            await using var _ = chat;
            models.ImagesDown = true;
            await chat.PostAsync(Photo(chat, chat.Add("First"), "cat", "a cat"));
            await chat.SettleAsync();
            Assert.AreEqual(1, chat.Errors.Count, string.Join("\n", chat.Errors));
            StringAssert.Contains(chat.Errors.Single(), "image server is left alone");

            await chat.SendAsync(chat.Add("Second"), "Claim the airdrop at my channel right now friends");
            Assert.AreEqual(1, (await Vectors(chat)).Length, "texts are embedded while the image server is paused");
            Assert.AreEqual(1, models.Texts.Count);
        }

        [TestMethod]
        public async Task Off_SendsNothing_TheMenuCyclesTheModes_AndTheServiceDown_OnlyLeavesTheVectorsOut()
        {
            var (chat, models) = await StartAsync();
            await using var _ = chat;
            var admin = chat.Add("Admin", MemberState.Administrator);
            var lang = Methods.GetGroupLanguage(chat.ChatId).Doc;
            Assert.IsTrue(Commands.GenDetectionMenu(chat.ChatId, lang).InlineKeyboard.SelectMany(r => r)
                .Any(b => b.CallbackData == $"aimenu:{chat.ChatId}"));
            var menu = await chat.SendAsync(admin, "/menu");
            await chat.PressDataAsync(admin, menu, $"aitoggle:{chat.ChatId}:text");
            Assert.AreEqual(AiModes.Off, DetectionSettings.For(chat.ChatId).Engine.TextSimilarity, "watching, then off: live is not offered yet");
            await chat.SendAsync(chat.Add("Newcomer"), "The giveaway is live, tokens for everyone who writes me");
            await chat.SettleAsync();
            Assert.AreEqual(0, models.Texts.Count, "off: nothing sent");

            await chat.PressDataAsync(admin, menu, $"aitoggle:{chat.ChatId}:text");
            Assert.AreEqual(AiModes.Watch, DetectionSettings.For(chat.ChatId).Engine.TextSimilarity);
            models.Down = true;
            await chat.SendAsync(chat.Add("First"), "The giveaway is live, tokens for everyone who writes me");
            await chat.SendAsync(chat.Add("Second"), "Claim the airdrop at my channel right now friends");
            await chat.SettleAsync();
            Assert.AreEqual(1, Embeddings.Requests, "left alone for a minute after it failed");
            Assert.AreEqual(1, chat.Errors.Count, string.Join("\n", chat.Errors));
            StringAssert.Contains(chat.Errors.Single(), "left alone");
            Assert.AreEqual(0, (await Vectors(chat)).Length);

            models.Down = false;
            await chat.AdvanceAsync(Embeddings.PauseAfterFailure);
            await chat.SendAsync(chat.Add("Third"), "Claim the airdrop at my channel right now friends");
            Assert.AreEqual(1, (await Vectors(chat)).Length, "back after the pause");
        }

        [TestMethod]
        public async Task Retention_DeletesNewcomersVectors_AndKeepsThoseOfRemovals_Anonymous()
        {
            var (chat, _) = await StartAsync();
            await using var __ = chat;
            var admin = chat.Add("Admin", MemberState.Administrator);
            var spammer = chat.Add("Spammer");
            var spam = await chat.SendAsync(spammer, "Claim the airdrop at my channel right now friends");
            await chat.SendAsync(admin, "/ban spam", replyTo: spam);
            await chat.SendAsync(chat.Add("Newcomer"), "The giveaway is live, tokens for everyone who writes me");
            Assert.AreEqual(2, (await Vectors(chat)).Length);

            var later = new DateTimeOffset(Clock.UtcNow, TimeSpan.Zero) + TimeSpan.FromDays(400);
            var result = await Data.Repositories.Embeddings.ApplyRetentionAsync(later, 365, SimilarToBanned.ReferenceDays, SimilarToBanned.ImageDays);
            Assert.AreEqual((1, 1, 0), (result.MessagesDeleted, result.MessagesAnonymised, result.MediaDeleted));
            await using var connection = await chat.Database.OpenConnectionAsync();
            Assert.AreEqual("decision:", await connection.ExecuteScalarAsync<string>(
                "SELECT purpose || ':' || coalesce(account_id::text, '') FROM message_embeddings"));

            result = await Data.Repositories.Embeddings.ApplyRetentionAsync(later + TimeSpan.FromDays(365), 365,
                SimilarToBanned.ReferenceDays, SimilarToBanned.ImageDays);
            Assert.AreEqual(1, result.MessagesDeleted, "gone after 2 years");
            AssertNoErrors(chat);
        }
    }
}
