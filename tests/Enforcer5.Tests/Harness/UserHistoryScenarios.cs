using System;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Harness
{
    /// <summary>History under /user: a member's joins of the group and the names they had (Daniel, 2026-12-22). Needs the test database.</summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class UserHistoryScenarios
    {
        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static async Task<string> HistoryAsync(HarnessChat chat, HarnessUser admin, long userId)
        {
            await PrincipalObserver.FlushAsync(); // written once a minute
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            await chat.SendAsync(admin, $"/user {userId}");
            await chat.PressAsync(admin, chat.LastBotMessage, "userhistory:");
            return chat.Telegram.LastMessageTo(admin.Id).Text;
        }

        [TestMethod]
        public async Task AnAdminSees_EveryJoin_AndEveryName_InPrivate()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Telegram.ParsesHtml = true;
            var admin = chat.Add("Boss", MemberState.Administrator);
            var member = chat.Add("Old <name>", username: "oldname");
            // One join, as a message and as a member update.
            await chat.JoinAsync(member);
            chat.Deliver(chat.MemberJoined(member, "https://t.me/+AbCdEfGh...", "Summer & sun"));
            await chat.CompleteAsync();
            await PrincipalObserver.FlushAsync();
            await chat.AdvanceAsync(TimeSpan.FromHours(1));
            var renamed = member with { FirstName = "New name", Username = null };
            chat.Deliver(chat.MemberJoined(renamed, addedBy: admin));
            await chat.CompleteAsync();

            var text = await HistoryAsync(chat, admin, member.Id);
            var lines = text.Split('\n').Where(l => l.StartsWith("•")).ToList();
            Assert.AreEqual(4, lines.Count, text);
            StringAssert.Contains(lines[0], "added by");
            StringAssert.Contains(lines[0], "Boss");
            StringAssert.Contains(lines[1], "with an invite link (Summer &amp; sun)");
            StringAssert.Contains(lines[2], "New name");
            StringAssert.Contains(lines[3], "Old &lt;name&gt; (@oldname)");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheCommand_TakesAReplyAnIdOrAUsername_AndAnswersInPrivate()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Boss", MemberState.Administrator);
            var member = chat.Add("Alex", username: "alexname");
            await chat.JoinAsync(member);
            var said = await chat.SendAsync(member, "hello");
            await PrincipalObserver.FlushAsync();
            foreach (var (command, replyTo) in new[] { ("/history", said), ($"/history {member.Id}", null), ("/history @alexname", null) })
            {
                await chat.AdvanceAsync(TimeSpan.FromSeconds(30));
                var before = chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id);
                await chat.SendAsync(admin, command, replyTo: replyTo);
                Assert.AreEqual(before + 1, chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id), command);
                StringAssert.Contains(chat.Telegram.LastMessageTo(admin.Id).Text, "Alex (@alexname)");
                Assert.IsFalse(chat.LastBotMessage.Text.Contains("alexname"), "not in the group");
            }
            await chat.AdvanceAsync(TimeSpan.FromSeconds(30));
            await chat.SendAsync(admin, "/history @nobodyknows");
            StringAssert.Contains(chat.LastBotMessage.Text, "Unable to get the users ID");
            await chat.SendAsync(member, $"/history {admin.Id}");
            Assert.IsFalse(chat.Telegram.SentMessages.Any(m => m.Chat.Id == member.Id), "admins only");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task SomeoneNeverSeenHere_ShowsNothing_ThoughKnownElsewhere()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Boss", MemberState.Administrator);
            var other = chat.Group(-1009990002);
            var stranger = other.Add("Secret name");
            await other.SendAsync(stranger, "hello");
            var text = await HistoryAsync(chat, admin, stranger.Id);
            Assert.IsFalse(text.Contains("Secret name"), text);
            Assert.AreEqual(2, text.Split("Nothing recorded").Length - 1);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task OnlyAdmins_AndOneWhoNeverStartedTheBot_IsTold()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Boss", MemberState.Administrator);
            var member = chat.Add("Member");
            await chat.SendAsync(member, "hello");
            await chat.SendAsync(admin, $"/user {member.Id}");
            var menu = chat.LastBotMessage;
            await chat.PressAsync(member, menu, "userhistory:");
            Assert.IsFalse(chat.Telegram.SentMessages.Any(m => m.Chat.Id == member.Id));
            chat.Telegram.SetNotStarted(admin.Id);
            await chat.PressAsync(admin, menu, "userhistory:");
            StringAssert.Contains(chat.Telegram.Accepted.Last(c => c.Method == "answerCallbackQuery").Text, "start me first");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public void LanguageChanges_AreNoNewName_AndLongHistoriesFitOneMessage()
        {
            var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(2, PostgresMemberHistoryRepository.Names(new[]
                { new PastName(at, "A", "x"), new PastName(at.AddDays(1), "A", "X"), new PastName(at.AddDays(2), "B", "x") }).Count);
            if (!Program.LangaugeList.Any()) Methods.IntialiseLanguages();
            var lang = Program.LangaugeList.First(l => l.Name == "English").Doc;
            var history = new MemberHistory(
                Enumerable.Range(0, 40).Select(i => new PastJoin(at.AddDays(-i), "added", new string('l', 32), 1234567890, new string('n', 128))).ToList(),
                at, Enumerable.Range(0, 40).Select(i => new PastName(at.AddDays(-i), new string('n', 128), new string('u', 32))).ToList());
            var text = Ids.Strip(Commands.UserHistoryText(history, 1234567890, "Group", lang));
            Assert.IsTrue(text.Length < 4096, text.Length.ToString());
            StringAssert.Contains(text, "…and 25 earlier");
        }
    }
}
