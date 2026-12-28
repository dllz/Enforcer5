using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Actions;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using Newtonsoft.Json;
using StackExchange.Redis;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// People told in private about their bans, tempbans and kicks, and the pinned list of their tempbans
    /// (Actions/MemberNotices, Actions/TempbanList; Daniel, 2026-12-28). The other edition is only its queue in Redis here.
    /// Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class MemberNoticeScenarios
    {
        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static Task SentAsync(HarnessChat chat) => chat.AdvanceAsync(TimeSpan.FromSeconds(5));

        private static List<Message> To(HarnessChat chat, HarnessUser user) =>
            chat.Telegram.SentMessages.Where(m => m.Chat.Id == user.Id && !chat.Telegram.WasDeleted(user.Id, m.Id)).ToList();

        private static List<MemberNotice> Handed(HarnessChat chat) =>
            chat.Hashes.All(MemberNotices.QueueKey(MemberNotices.OtherEdition)).Values
                .Select(JsonConvert.DeserializeObject<MemberNotice>).ToList();

        private static async Task<HarnessUser> ActAsync(HarnessChat chat, HarnessUser admin, string command, HarnessUser member = null)
        {
            member ??= chat.Add("Member");
            chat.Telegram.SetMember(chat.ChatId, member.Id, MemberState.Member);
            var post = await chat.SendAsync(member, "hello");
            await chat.SendAsync(admin, command, replyTo: post);
            await SentAsync(chat);
            return member;
        }

        private static async Task<(HarnessChat Chat, HarnessUser Admin)> StartAsync()
        {
            var chat = await HarnessChat.StartAsync(title: "Fish & <Chips>");
            chat.Telegram.ParsesHtml = true;
            return (chat, chat.Add("Admin", MemberState.Administrator));
        }

        [TestMethod]
        public async Task ABan_IsToldWithTheAdminsReason_AndNotByWhom()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var member = await ActAsync(chat, admin, "/ban too <loud>");

            var text = To(chat, member).Single().Text;
            StringAssert.Contains(text, "banned from <b>Fish &amp; &lt;Chips&gt;</b>");
            StringAssert.Contains(text, "Reason: too &lt;loud&gt;");
            Assert.IsFalse(text.Contains("Admin"));
            Assert.AreEqual(0, chat.Telegram.Pinned(member.Id).Count, "no list for a ban without an end");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ABannedBot_IsNotTold_AlsoWhenBannedAgain()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var bot = chat.Add("Spam bot", isBot: true);
            await using (var connection = await chat.Database.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await Enforcer5.Storage.PrincipalResolver.EnsureUserAsync(connection, transaction, bot.Id, isBot: true);
                await transaction.CommitAsync();
            }

            // The ban's own record knows only the id; it must not turn the bot into a person.
            for (var i = 0; i < 2; i++)
            {
                chat.Telegram.SetMember(chat.ChatId, bot.Id, MemberState.Member);
                await chat.SendAsync(admin, $"/ban {bot.Id}");
                await SentAsync(chat);
                await chat.SettleAsync();
                Assert.IsTrue(await Repositories.MemberHistory.IsBotAsync(bot.Id), "still known as a bot");
            }

            Assert.AreEqual(0, To(chat, bot).Count);
            Assert.AreEqual(0, Handed(chat).Count, "nor by the other bot");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task EveryKick_IsTold_WithAButtonToJoinAgain()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            chat.Telegram.SetPublic(chat.ChatId, "fishgroup", false);
            ChatDetails.ResetForTests();
            var member = await ActAsync(chat, admin, "/kick");
            await ActAsync(chat, admin, "/kick", member);

            var told = To(chat, member);
            Assert.AreEqual(2, told.Count);
            Assert.AreEqual("https://t.me/fishgroup", told[0].ReplyMarkup.InlineKeyboard.Single().Single().Url);
            Assert.AreEqual("Join Fish & <Chips>", told[0].ReplyMarkup.InlineKeyboard.Single().Single().Text);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TempbansInSeveralGroups_ShareOnePinnedList_ThatEmptiesAsTheyEnd()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var second = chat.Group(-1009876543210, "Second");
            second.Telegram.SetMember(second.ChatId, admin.Id, MemberState.Administrator);
            var member = await ActAsync(chat, admin, "/tempban 5 h");
            var list = chat.Telegram.Pinned(member.Id).Single();
            await ActAsync(second, admin, "/tempban 2 h", member);

            Assert.AreSame(list, chat.Telegram.Pinned(member.Id).Single(), "the same message, edited");
            Assert.AreEqual(3, To(chat, member).Count, "two notices and the list");
            Assert.IsTrue(list.Text.IndexOf("Second") < list.Text.IndexOf("Fish"), "soonest first");
            StringAssert.Contains(list.Text, "format=\"r\"");

            await chat.AdvanceAsync(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
            await chat.CompleteAsync();
            Bot.Dispatch(() => { Methods.CheckTempBans(null); return Task.CompletedTask; });
            await SentAsync(chat);
            Assert.IsFalse(list.Text.Contains("Second"));
            StringAssert.Contains(list.Text, "Fish");
            StringAssert.Contains(To(chat, member).Last().Text, "Your ban from <b>Second</b> has ended");

            await chat.ExpireTempbansAsync();
            await SentAsync(chat);
            Assert.AreEqual(0, chat.Telegram.Pinned(member.Id).Count);
            Assert.AreEqual("You have no running tempbans.", list.Text);
            Assert.IsNull(chat.Keys[TempbanList.HeldKey(member.Id)]);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TempbansEndingAtTheSameMoment_AreEachTold()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var second = chat.Group(-1009876543210, "Second");
            second.Telegram.SetMember(second.ChatId, admin.Id, MemberState.Administrator);
            var member = await ActAsync(chat, admin, "/tempban 2 h");
            await ActAsync(second, admin, "/tempban 2 h", member);
            await chat.ExpireTempbansAsync();
            await SentAsync(chat);

            Assert.AreEqual(2, To(chat, member).Count(m => m.Text.Contains("has ended")));
            Assert.AreEqual(0, chat.Telegram.Pinned(member.Id).Count);
            Assert.AreEqual(0, chat.Telegram.LimitRefusals.Count);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ComingBackEarly_AndAPermanentBan_TakeTheTempbanOffTheList()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var back = await ActAsync(chat, admin, "/tempban 2 h");
            await chat.JoinAsync(back);
            await SentAsync(chat);
            Assert.AreEqual(0, chat.Telegram.Pinned(back.Id).Count);
            Assert.IsFalse(To(chat, back).Any(m => m.Text.Contains("has ended")), "they know: they are in");

            var banned = await ActAsync(chat, admin, "/tempban 2 h");
            await chat.SendAsync(admin, $"/ban {banned.Id}");
            await SentAsync(chat);
            Assert.AreEqual(0, chat.Telegram.Pinned(banned.Id).Count);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task WhoDidNotStartThisBot_IsHandedToTheOther_Once()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var member = chat.Add("Member");
            chat.Telegram.SetNotStarted(member.Id);
            await ActAsync(chat, admin, "/tempban 2 h", member);

            var handed = Handed(chat).Single();
            Assert.AreEqual(NoticeKind.Tempban, handed.Kind);
            Assert.IsTrue(handed.HandedOver);
            Assert.AreEqual("Fish & <Chips>", handed.Title);

            // One from the other bot that this one cannot send either goes nowhere.
            chat.Hashes[MemberNotices.QueueKey(BanHistory.Edition), "x"] = JsonConvert.SerializeObject(
                handed with { Id = "x", UserId = member.Id, CreatedUtc = chat.Clock.UtcNow });
            await chat.AdvanceAsync(MemberNotices.CheckEvery + TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, chat.Hashes.All(MemberNotices.QueueKey(BanHistory.Edition)).Count);
            Assert.AreEqual(1, Handed(chat).Count);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ANoticeFromTheOtherBot_IsSent_WithItsList_UnlessItIsTooOld()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var member = chat.Add("Member");
            await Repositories.Tempbans.ScheduleAsync(-100555, member.Id, chat.Clock.UtcNow.AddHours(3), chat.Clock.UtcNow);
            var notice = new MemberNotice
            {
                Id = "a", Kind = NoticeKind.Tempban, UserId = member.Id, ChatId = -100555, Title = "Elsewhere", HandedOver = true,
                UntilUtc = chat.Clock.UtcNow.AddHours(3), CreatedUtc = chat.Clock.UtcNow
            };
            var queue = MemberNotices.QueueKey(BanHistory.Edition);
            chat.Hashes[queue, "a"] = JsonConvert.SerializeObject(notice);
            chat.Hashes[queue, "b"] = JsonConvert.SerializeObject(
                notice with { Id = "b", Kind = NoticeKind.Kick, CreatedUtc = chat.Clock.UtcNow.AddHours(-2) });
            await chat.AdvanceAsync(MemberNotices.CheckEvery + TimeSpan.FromSeconds(5));

            Assert.AreEqual(2, To(chat, member).Count);
            StringAssert.Contains(To(chat, member)[0].Text, "Elsewhere");
            Assert.AreEqual(1, chat.Telegram.Pinned(member.Id).Count);
            Assert.AreEqual(0, chat.Hashes.All(queue).Count);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task BlockingTheBotThatHoldsTheList_PassesItOn()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var second = chat.Group(-1009876543210, "Second");
            second.Telegram.SetMember(second.ChatId, admin.Id, MemberState.Administrator);
            var member = await ActAsync(chat, admin, "/tempban 5 h");
            await ActAsync(second, admin, "/tempban 2 h", member);
            chat.Telegram.SetNotStarted(member.Id);
            await chat.SendAsync(admin, $"/unban {member.Id}");
            await SentAsync(chat);

            CollectionAssert.AreEquivalent(new[] { NoticeKind.Ended, NoticeKind.List }, Handed(chat).Select(n => n.Kind).ToArray());
            Assert.IsTrue(Handed(chat).Single(n => n.Kind == NoticeKind.List).Create);
            Assert.IsNull(chat.Keys[TempbanList.HeldKey(member.Id)]);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AListTheOtherBotHolds_IsLeftToIt_UntilTheyAskHere()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var member = chat.Add("Member");
            chat.Keys[TempbanList.HeldKey(member.Id)] = $"{MemberNotices.OtherEdition}:42";
            await ActAsync(chat, admin, "/tempban 5 h", member);
            Assert.AreEqual(0, chat.Telegram.Pinned(member.Id).Count);
            Assert.AreEqual(NoticeKind.List, Handed(chat).Single().Kind);

            await PrivateAsync(chat, member, "/mytempbans");
            Assert.AreEqual(1, chat.Telegram.Pinned(member.Id).Count);
            Assert.AreEqual(42, Handed(chat).Single(n => n.Kind == NoticeKind.Unpin).MessageId);
            AssertNoErrors(chat);
        }

        private static async Task PrivateAsync(HarnessChat chat, HarnessUser user, string text)
        {
            var message = chat.Text(user, text);
            message.Chat = new Chat { Id = user.Id, Type = ChatType.Private, FirstName = user.FirstName };
            await chat.PostAsync(message);
            await SentAsync(chat);
        }

        [TestMethod]
        public async Task MyTempbans_SendsAFreshList_InsteadOfTheOldOne()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var member = await ActAsync(chat, admin, "/tempban 5 h");
            var old = chat.Telegram.Pinned(member.Id).Single();
            await PrivateAsync(chat, member, "/mytempbans");
            var fresh = chat.Telegram.Pinned(member.Id).Single();
            Assert.AreNotEqual(old.Id, fresh.Id);
            Assert.IsTrue(chat.Telegram.WasDeleted(member.Id, old.Id));

            var nobody = chat.Add("Nobody");
            await PrivateAsync(chat, nobody, "/mytempbans");
            Assert.AreEqual("You have no running tempbans.", To(chat, nobody).Single().Text);
            Assert.AreEqual(0, chat.Telegram.Pinned(nobody.Id).Count);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ATempbanCenturiesAway_IsShownWithoutATimer()
        {
            var (chat, _) = await StartAsync();
            await using var __ = chat;
            var member = chat.Add("Member");
            await Repositories.Tempbans.ScheduleAsync(chat.ChatId, member.Id, new DateTime(2969, 1, 1, 0, 0, 0, DateTimeKind.Utc), chat.Clock.UtcNow);
            await PrivateAsync(chat, member, "/mytempbans");
            var text = To(chat, member).Single().Text;
            StringAssert.Contains(text, "2969-01-01 00:00 UTC");
            Assert.IsFalse(text.Contains("tg-time"));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task LosingRedis_TheListIsFoundAgain_UnlessTheyPinnedSomethingElse()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var second = chat.Group(-1009876543210, "Second");
            second.Telegram.SetMember(second.ChatId, admin.Id, MemberState.Administrator);
            var member = await ActAsync(chat, admin, "/tempban 5 h");
            chat.Keys[TempbanList.HeldKey(member.Id)] = null;
            await ActAsync(second, admin, "/tempban 2 h", member);
            var list = chat.Telegram.Pinned(member.Id).Single();
            Assert.AreEqual($"{BanHistory.Edition}:{list.Id}", chat.Keys[TempbanList.HeldKey(member.Id)]);

            chat.Keys[TempbanList.HeldKey(member.Id)] = null;
            chat.Telegram.PinByUser(member.Id, new Message { Id = 5, From = member.ToUser(), Text = "⏳ Your tempbans, my own note" });
            await ActAsync(second, admin, "/tempban 3 h", member);
            Assert.AreEqual(3, chat.Telegram.Pinned(member.Id).Count, "the old one, theirs, and a new one");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task RedisDownDuringABan_TheBanStands_AndTheNoticeIsSentDirectly()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            chat.Redis.Setup(r => r.HashSetAsync(It.Is<RedisKey>(k => k.ToString().StartsWith("membernotices:")), It.IsAny<RedisValue>(),
                    It.IsAny<RedisValue>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
                .ThrowsAsync(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "down"));
            var member = await ActAsync(chat, admin, "/ban");
            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, member.Id));
            Assert.AreEqual(1, To(chat, member).Count);
            Assert.AreEqual(1, chat.Errors.Count, "reported");
        }

        [TestMethod]
        public async Task WaitingNotices_SurviveARateLimitAndARestart()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var member = chat.Add("Member");
            chat.Telegram.StartStorm(c => c.ChatId == member.Id, TimeSpan.FromSeconds(60), 40);
            await ActAsync(chat, admin, "/tempban 5 h", member);
            Assert.AreEqual(0, To(chat, member).Count);
            await chat.CrashAndRestartAsync();
            await chat.AdvanceAsync(TimeSpan.FromMinutes(3));
            Assert.AreEqual(2, To(chat, member).Count, "the notice and the list, once each");
            Assert.AreEqual(1, chat.Telegram.Pinned(member.Id).Count);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task NothingIsSaid_WhenTheGroupTurnedItOff_OrTheyLeftByKickme()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var leaver = chat.Add("Leaver");
            await chat.SendAsync(leaver, "/kickme");
            await SentAsync(chat);
            Assert.AreEqual(0, To(chat, leaver).Count);

            Assert.IsTrue(GroupConfigs.For(chat.ChatId).Flag(ConfigFlag.MemberNotices), "on for every group");
            await chat.SendAsync(admin, "/menu");
            var menu = To(chat, admin).Last();
            await chat.PressDataAsync(admin, menu, $"menuMemberNotices:{chat.ChatId}");
            Assert.IsFalse(GroupConfigs.For(chat.ChatId).Flag(ConfigFlag.MemberNotices));
            GroupConfigs.ResetForTests();
            Assert.IsFalse(GroupConfigs.For(chat.ChatId).Flag(ConfigFlag.MemberNotices), "kept in PostgreSQL");
            foreach (var command in new[] { "/ban", "/tempban 2 h", "/kick" })
                Assert.AreEqual(0, To(chat, await ActAsync(chat, admin, command)).Count, command);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task RaidsGlobalBansAndBatches_SayNothing()
        {
            var (chat, _) = await StartAsync();
            await using var __ = chat;
            foreach (var source in new[] { ActionSource.Raid, ActionSource.GlobalBan, ActionSource.Batch })
            {
                var member = chat.Add("Member");
                Bot.Dispatch(() =>
                {
                    ActionSeam.Run(new ActionRequest { Kind = ActionKind.Ban, ChatId = chat.ChatId, TargetId = member.Id, Source = source });
                    return Task.CompletedTask;
                });
                await SentAsync(chat);
                Assert.AreEqual(0, To(chat, member).Count, source.ToString());
            }
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ASilentRun_SaysNothing()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var member = chat.Add("Member");
            Bot.Dispatch(() =>
            {
                using (AdminChatRun.Begin(chat.ChatId, -100777, 5, silent: true))
                    ActionSeam.Run(new ActionRequest
                        { Kind = ActionKind.Ban, ChatId = chat.ChatId, TargetId = member.Id, ActorId = admin.Id, Source = ActionSource.Command });
                return Task.CompletedTask;
            });
            await SentAsync(chat);
            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, member.Id));
            Assert.AreEqual(0, To(chat, member).Count);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheLanguageOfTheirApp_GoesWithTheNotice()
        {
            var (chat, admin) = await StartAsync();
            await using var _ = chat;
            var member = chat.Add("Member", languageCode: "de");
            chat.Telegram.SetNotStarted(member.Id);
            await ActAsync(chat, admin, "/ban", member);
            Assert.AreEqual("de", Handed(chat).Single().LanguageCode);
            AssertNoErrors(chat);
        }

        [DataTestMethod]
        [DataRow("https://t.me/+abc", true)]
        [DataRow("http://t.me/abc", true)]
        [DataRow("t.me/abc", false)]
        [DataRow("https://a b.c", false)]
        [DataRow("ask an admin", false)]
        [DataRow(null, false)]
        public void OnlyRealLinks_BecomeAButton(string link, bool expected) => Assert.AreEqual(expected, MemberNotices.IsLink(link));
    }
}
