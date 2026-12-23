using System;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Handlers;
using Enforcer5.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Button data someone made up (2026-12-23): Telegram passes on whatever a client sends, on any bot message
    /// they can see. An admin button needs a group in its data that the presser is admin of, and one that belongs
    /// to its message acts on that group only. Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class ForgedButtonScenarios
    {
        private const long OtherGroup = -1009990003;

        private static readonly string[] OwnMessageButtons =
        {
            "resetwarns", "removewarn", "userbuttonresetwarn", "userbuttonremwarns", "userbuttonbanuser"
        };

        /// <summary>A member with two warns, and someone who is only a member here but admin of another group.</summary>
        private static async Task<(HarnessUser Admin, HarnessUser Forger, HarnessUser Victim, Message Warn)> SetUpAsync(HarnessChat chat)
        {
            var admin = chat.Add("Boss", MemberState.Administrator);
            var forger = chat.Add("Forger");
            var victim = chat.Add("Victim");
            var other = chat.Group(OtherGroup);
            other.Telegram.SetMember(OtherGroup, forger.Id, MemberState.Administrator);
            var said = await chat.SendAsync(victim, "hello");
            await chat.SendAsync(admin, "/warn", replyTo: said);
            await chat.SendAsync(admin, "/warn", replyTo: said);
            Assert.AreEqual(2, chat.WarnCount(victim));
            return (admin, forger, victim, chat.LastBotMessage);
        }

        [TestMethod]
        public async Task AMember_CannotBanOrClearWarns_WithMadeUpData()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (_, forger, victim, warn) = await SetUpAsync(chat);
            foreach (var button in OwnMessageButtons)
                foreach (var group in new[] { "", " ", "0", "x", chat.ChatId.ToString(), OtherGroup.ToString() })
                {
                    await chat.PressDataAsync(forger, warn, $"{button}:{group}:{victim.Id}");
                    await chat.AdvanceAsync(TimeSpan.FromMinutes(1)); // not held back by the command limits
                    Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, victim.Id), $"{button}:{group}");
                    Assert.AreEqual(2, chat.WarnCount(victim), $"{button}:{group}");
                }
            await chat.PressDataAsync(forger, warn, "userbuttonbanuser");
            Assert.AreEqual(0, chat.Errors.Count, string.Join("\n", chat.Errors));
        }

        [TestMethod]
        public async Task AnAdmin_StillCan()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, _, victim, warn) = await SetUpAsync(chat);
            await chat.PressAsync(admin, warn, "removewarn:");
            Assert.AreEqual(1, chat.WarnCount(victim));
            await chat.SendAsync(admin, $"/user {victim.Id}");
            await chat.PressAsync(admin, chat.Telegram.SentMessages.Last(m => m.ReplyMarkup?.InlineKeyboard
                .SelectMany(r => r).Any(b => b.CallbackData?.StartsWith("userbuttonbanuser:") == true) == true), "userbuttonbanuser:");
            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, victim.Id));
            Assert.AreEqual(0, chat.Errors.Count, string.Join("\n", chat.Errors));
        }

        [TestMethod]
        public void TheGroupInTheData()
        {
            Assert.AreEqual(-1001L, UpdateHandler.CallbackChat(new[] { "back", "-1001" }));
            foreach (var args in new[] { new[] { "back" }, new[] { "back", "" }, new[] { "back", "x" }, new[] { "back", "0" } })
                Assert.IsNull(UpdateHandler.CallbackChat(args));
            var call = new CallbackQuery { Message = new Message { Chat = new Chat { Id = -1001 } } };
            Assert.AreEqual(-1001L, UpdateHandler.OwnCallbackChat(call, new[] { "back", "-1001" }));
            Assert.IsNull(UpdateHandler.OwnCallbackChat(call, new[] { "back", "-1002" }));
            Assert.IsNull(UpdateHandler.OwnCallbackChat(new CallbackQuery(), new[] { "back", "-1001" }));
        }
    }
}
