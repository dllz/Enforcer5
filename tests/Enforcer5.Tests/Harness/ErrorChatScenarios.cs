using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Failures the error chat showed on 2026-12-26: /ban forwarding what cannot be forwarded, the direct messages chat
    /// of a channel taken for a group, and a command given a username the bot does not know.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class ErrorChatScenarios
    {
        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        [TestMethod]
        public async Task ChannelDirectMessages_AreLeftAlone()
        {
            await using var chat = await HarnessChat.StartAsync();
            var member = chat.Add("Member");
            var bot = chat.Add("Spam", MemberState.Left, "addedspambot", isBot: true);
            var direct = new Chat { Id = chat.ChatId, Type = ChatType.Supergroup, Title = "Channel", IsDirectMessages = true };

            var joined = chat.MemberJoined(bot, addedBy: member);
            joined.ChatMember.Chat = direct;
            chat.Deliver(joined);
            var post = chat.Text(member, "/id");
            post.Chat = direct;
            await chat.PostAsync(post);

            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, bot.Id));
            Assert.AreEqual(0, chat.Telegram.Calls.Count(c => c.ChatId == chat.ChatId && c.Method is "sendMessage" or "banChatMember"));
            AssertNoErrors(chat);
        }
    }
}
