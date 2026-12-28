using System;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Harness
{
    /// <summary>Several commands in one reply (<c>/ban /d</c>; Models/CommandChain). Needs the test database.</summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class CommandChainScenarios
    {
        private const long LogChannel = -1005550009;

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        [TestMethod]
        public async Task BanAndDelete_BothDone_EachLogged_WithItsOwnReason()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var spammer = chat.Add("Spammer");
            await GroupConfigs.ChangeAsync(chat.ChatId, Enforcer5.Data.ConfigChange.SetLogChat(LogChannel));
            var post = await chat.SendAsync(spammer, "buy now");

            var command = await chat.SendAsync(admin, "/ban selling things /d", replyTo: post);
            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));

            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, spammer.Id));
            Assert.IsTrue(chat.Telegram.WasDeleted(chat.ChatId, post.MessageId), "the post");
            Assert.IsTrue(chat.Telegram.WasDeleted(chat.ChatId, command.MessageId), "the command, as /d does");
            var records = await Enforcer5.Data.Repositories.BanHistory.GetSanctionsAsync(chat.ChatId, spammer.Id, 5);
            Assert.AreEqual("selling things", records.Single().Reason);
            var logged = string.Join("\n", chat.Telegram.SentMessages.Where(m => m.Chat.Id == LogChannel).Select(m => m.Text));
            StringAssert.Contains(logged, "/ban selling things");
            StringAssert.Contains(logged, "/d");
            Assert.IsFalse(logged.Contains("things /d"), "a line each");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ARefusedBan_StillDeletes_AndWarnsKeepTheirCount()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var other = chat.Add("Other admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var post = await chat.SendAsync(other, "oops");
            await chat.SendAsync(admin, "/ban /delmsg", replyTo: post);
            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            Assert.AreEqual(MemberState.Administrator, chat.Telegram.GetMember(chat.ChatId, other.Id));
            Assert.IsTrue(chat.Telegram.WasDeleted(chat.ChatId, post.MessageId));

            var rude = await chat.SendAsync(member, "rude");
            await chat.SendAsync(admin, "/warn /d", replyTo: rude);
            Assert.AreEqual(1, chat.WarnCount(member));
            Assert.IsTrue(chat.Telegram.WasDeleted(chat.ChatId, rude.MessageId));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AMember_CanDoNothingByIt_AndWithoutAReplyItIsAsBefore()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var target = chat.Add("Target");
            var post = await chat.SendAsync(target, "hello");
            await chat.SendAsync(member, "/ban /d", replyTo: post);
            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, target.Id));
            Assert.IsFalse(chat.Telegram.WasDeleted(chat.ChatId, post.MessageId));

            // No reply: the whole rest is the command's text, as it was.
            await chat.SendAsync(admin, $"/ban {target.Id} /d");
            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, target.Id));
            Assert.IsFalse(chat.Telegram.WasDeleted(chat.ChatId, post.MessageId));
            AssertNoErrors(chat);
        }
    }
}
