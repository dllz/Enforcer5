using System;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// What commands and buttons answer when they are not simply carried out, pinned end to end before deciding was split
    /// from doing (Models/CommandAccess, ModerationCommand, ReportDecisions). Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class CommandDecisionScenarios
    {
        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static string S(HarnessChat chat, string key, params object[] args) =>
            Methods.GetLocaleString(Methods.GetGroupLanguage(chat.ChatId).Doc, key, args);

        /// <summary>What the bot said in the group in answer to <paramref name="text"/>; far enough apart for the limits.</summary>
        private static async Task<string[]> SayAsync(HarnessChat chat, HarnessUser from, string text, Message replyTo = null)
        {
            await chat.AdvanceAsync(TimeSpan.FromMinutes(2));
            var before = chat.Telegram.SentMessages.Count(m => m.Chat.Id == chat.ChatId);
            await chat.SendAsync(from, text, replyTo);
            return chat.Telegram.SentMessages.Where(m => m.Chat.Id == chat.ChatId).Skip(before).Select(m => m.Text?.Trim()).ToArray();
        }

        private static void Says(string[] said, params string[] expected) =>
            CollectionAssert.AreEqual(expected.Select(e => e.Trim()).ToArray(), said, string.Join(" | ", said));

        [TestMethod]
        public async Task WhoMayRunACommand()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var other = chat.Add("Other");
            var dev = chat.Add("Dev", id: 125311351);
            var post = await chat.SendAsync(other, "hello");

            Says(await SayAsync(chat, member, "/kick", post), S(chat, "userNotAdmin"));
            Says(await SayAsync(chat, member, "/delmsg"), S(chat, "userNotAdmin")); // before the missing reply
            Says(await SayAsync(chat, admin, "/delmsg"), S(chat, "noReply"));
            Says(await SayAsync(chat, dev, "/delmsg"), S(chat, "noReply")); // a dev is no admin here, and may
            Says(await SayAsync(chat, admin, "/msgid", post)); // for devs: not a word
            Says(await SayAsync(chat, admin, "/rektlist")); // for global admins
            Says(await SayAsync(chat, admin, "/makelangadmin", post)); // for language admins
            Says(await SayAsync(chat, admin, "/makelangadmin"), S(chat, "noReply")); // the reply is asked for first
            Says(await SayAsync(chat, admin, "/nosuchcommand"));
            Says(await SayAsync(chat, admin, "/kick@SomeOtherBot", post));
            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, other.Id));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AGroupCommand_InPrivate_DoesNothing()
        {
            await using var chat = await HarnessChat.StartAsync();
            var member = chat.Add("Member");
            var message = chat.Text(member, "/kickme");
            message.Chat = new Chat { Id = member.Id, Type = ChatType.Private, FirstName = "Member" };
            await chat.PostAsync(message);
            Assert.IsFalse(chat.Telegram.SentMessages.Any());
            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, member.Id));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task WhoABanAppliesTo()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");

            // Nobody named is the admin themselves; so is the bot: nothing happens and nothing is said.
            Says(await SayAsync(chat, admin, "/ban"));
            Says(await SayAsync(chat, admin, $"/ban {HarnessChat.BotUser.Id}"));
            Says(await SayAsync(chat, admin, "/kick"));
            Says(await SayAsync(chat, admin, "/mute"));
            Says(await SayAsync(chat, admin, $"/ban {chat.ChatId}"), S(chat, "cannotbanadmin"));
            Says(await SayAsync(chat, admin, $"/mute {chat.ChatId}"), S(chat, "cannotmuteadmin"));
            Says(await SayAsync(chat, admin, "/mute -1005550001"), S(chat, "cannotMuteChannel"));
            StringAssert.Contains((await SayAsync(chat, admin, "/ban @nobodyknows")).Single(), "UnableToResolveUsername");
            Assert.IsFalse(chat.Telegram.Calls.Any(c => c.Method is "banChatMember" or "restrictChatMember" or "banChatSenderChat"));

            var not = await SayAsync(chat, admin, $"/unban {member.Id}");
            Assert.AreEqual(1, not.Length);
            StringAssert.StartsWith(not[0], S(chat, "userNotBanned", "|").Trim().Split('|')[0]);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TempbanAndTempmute_ReadWhoAndHowLong()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var post = await chat.SendAsync(member, "hello");

            Says(await SayAsync(chat, admin, "/tempban"));
            Says(await SayAsync(chat, admin, "/tempban somebody 2h"), S(chat, "incorrectArgument"));
            Says(await SayAsync(chat, admin, $"/tempban {member.Id} 2 weeks"), S(chat, "invalidDuration"));
            Says(await SayAsync(chat, admin, "/tempban 400 days", post), S(chat, "invalidDuration"));
            Says(await SayAsync(chat, admin, "/tempmute 2 weeks", post), S(chat, "invalidDuration"));
            Says(await SayAsync(chat, admin, $"/tempban {HarnessChat.BotUser.Id} 2h"));
            Assert.AreEqual(0, (await chat.TempbansAsync()).Length);

            await SayAsync(chat, admin, $"/tempban {member.Id} 90");
            var ban = (await chat.TempbansAsync()).Single();
            Assert.AreEqual(member.Id, ban.UserId);
            Assert.AreEqual(90, (ban.Until - chat.Clock.UtcNow).TotalMinutes, 1);

            // Without a length: the group's own, a day unless it set one.
            var second = chat.Add("Second");
            await SayAsync(chat, admin, "/tempban", await chat.SendAsync(second, "hi"));
            var until = (await chat.TempbansAsync()).Single(t => t.UserId == second.Id).Until;
            Assert.AreEqual(1440, (until - chat.Clock.UtcNow).TotalMinutes, 1);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task WhenAReportIsTaken()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var second = chat.Add("Second", MemberState.Administrator);
            var member = chat.Add("Member");
            var spam = await chat.SendAsync(chat.Add("Spammer"), "buy now");
            var byAdmin = await chat.SendAsync(second, "rules, please");
            int Copies() => chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id);

            Says(await SayAsync(chat, admin, "/report", spam)); // an admin needs no report
            Says(await SayAsync(chat, member, "/report", byAdmin)); // nor is one taken about an admin
            Says(await SayAsync(chat, member, "/report", chat.Telegram.SentMessages.LastOrDefault(m => m.Chat.Id == chat.ChatId) ?? BotPost(chat)));
            Assert.AreEqual(0, Copies());

            Assert.AreEqual(1, (await SayAsync(chat, member, "/report", spam)).Length);
            Assert.AreEqual(1, Copies());
            Says(await SayAsync(chat, member, "/report", spam), S(chat, "alreadyFlagged"));
            Says(await SayAsync(chat, member, "/report", byAdmin), S(chat, "alreadyFlagged")); // though it went nowhere
            Assert.AreEqual(1, Copies());

            await SayAsync(chat, admin, "/reportoff", spam);
            await chat.RoleAsync(Enforcer5.Data.RoleList.ReportBlocked, member.Id);
            Says(await SayAsync(chat, member, "@admin help"));
            Assert.AreEqual(1, Copies());
            AssertNoErrors(chat);
        }

        private static Message BotPost(HarnessChat chat) => new Message
        {
            Id = chat.Telegram.NextMessageId(), Chat = new Chat { Id = chat.ChatId, Type = ChatType.Supergroup },
            From = HarnessChat.BotUser, Date = chat.Clock.UtcNow, Text = "a bot's own post"
        };

        [TestMethod]
        public async Task ReportsOff_NothingIsSent()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            await GroupConfigs.ChangeAsync(chat.ChatId, Enforcer5.Data.ConfigChange.SetFlag(Enforcer5.Data.ConfigFlag.Reports, false));
            Says(await SayAsync(chat, member, "/report", await chat.SendAsync(chat.Add("Spammer"), "buy now")));
            Assert.IsFalse(chat.Telegram.SentMessages.Any(m => m.Chat.Id == admin.Id));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task WhatAReportCopySaysAndOffers()
        {
            await using var chat = await HarnessChat.StartAsync(username: "harnessgroup");
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var spammer = chat.Add("Spammer");
            string[] Buttons(Message m) => m.ReplyMarkup.InlineKeyboard.SelectMany(r => r)
                .Select(b => b.CallbackData?.Split(':')[0] ?? "url").OrderBy(b => b, StringComparer.Ordinal).ToArray();

            await SayAsync(chat, member, "/report spamming", await chat.SendAsync(spammer, "buy now"));
            var about = chat.Telegram.LastMessageTo(admin.Id);
            StringAssert.Contains(about.Text, "/report spamming");
            CollectionAssert.IsSubsetOf(new[] { "banflag", "delflag", "kickflag", "solveflag", "url", "warnflag" }, Buttons(about));

            await SayAsync(chat, member, "/report something is off");
            var general = chat.Telegram.LastMessageTo(admin.Id);
            Assert.IsFalse(general.Text.Contains("something is off"), "the forwarded report says it");
            Assert.IsFalse(Buttons(general).Any(b => b is "banflag" or "delflag" or "kickflag" or "warnflag"));
            CollectionAssert.IsSubsetOf(new[] { "solveflag", "url" }, Buttons(general));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task WhatSolvedAnswers()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var report = await chat.SendAsync(member, "/report something is off");

            Says(await SayAsync(chat, admin, "/solved abc"), S(chat, "incorrectArgument"));
            Says(await SayAsync(chat, admin, "/solved"));
            Says(await SayAsync(chat, admin, "/solved 987654"), S(chat, "reportNotFound"));
            Says(await SayAsync(chat, admin, $"/solved {report.MessageId}"), S(chat, "markSolved"));
            var again = await SayAsync(chat, admin, "/solved", report);
            Assert.AreEqual(1, again.Length);
            StringAssert.StartsWith(again[0], S(chat, "alreadySolved", "|", "|").Trim().Split('|')[0]);
            AssertNoErrors(chat);
        }
    }
}
