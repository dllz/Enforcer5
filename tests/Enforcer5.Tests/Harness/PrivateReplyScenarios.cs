using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Commands a group answers in private (rules, about, admin list, help, extras). Until 2026-11-30 a member who had not
    /// started the bot got "start the bot first" and "I have sent you the message to our private chat" at once (Daniel).
    /// Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class PrivateReplyScenarios
    {
        private const string Sent = "I have sent you the message to our private chat";
        private const string StartFirst = "start the bot first";

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static string[] InGroup(HarnessChat chat) =>
            chat.Telegram.SentMessages.Where(m => m.Chat.Id == chat.ChatId).Select(m => m.Text ?? "").ToArray();

        private static async Task<HarnessChat> PrivateAsync()
        {
            var chat = await HarnessChat.StartAsync();
            foreach (var flag in new[] { ConfigFlag.RulesPrivate, ConfigFlag.AboutPrivate, ConfigFlag.ModlistPrivate, ConfigFlag.HelpPrivate, ConfigFlag.ExtraPrivate })
                GroupConfigs.Change(chat.ChatId, ConfigChange.SetFlag(flag, true));
            GroupConfigs.Change(chat.ChatId, ConfigChange.SetExtra("#games", ExtraConfig.OfText("Games at 8")));
            await chat.CompleteAsync();
            return chat;
        }

        [DataTestMethod]
        [DataRow("/rules")]
        [DataRow("/about")]
        [DataRow("/adminlist")]
        [DataRow("/help")]
        [DataRow("#games")]
        public async Task NotStarted_GetsOnlyStartMe_Started_GetsOnlySent(string command)
        {
            await using var chat = await PrivateAsync();
            var stranger = chat.Add("Stranger");
            var regular = chat.Add("Regular");
            chat.Telegram.SetNotStarted(stranger.Id);

            await chat.SendAsync(stranger, command);
            var said = InGroup(chat);
            Assert.AreEqual(1, said.Count(t => t.Contains(StartFirst)), string.Join("\n", said));
            Assert.AreEqual(0, said.Count(t => t.Contains(Sent)), string.Join("\n", said));

            await chat.SendAsync(regular, command);
            said = InGroup(chat);
            Assert.AreEqual(1, said.Count(t => t.Contains(Sent)), string.Join("\n", said));
            Assert.AreEqual(1, said.Count(t => t.Contains(StartFirst)), "no second start me");
            Assert.IsTrue(chat.Telegram.SentMessages.Any(m => m.Chat.Id == regular.Id), "it arrived in private");
            AssertNoErrors(chat);
        }
    }
}
