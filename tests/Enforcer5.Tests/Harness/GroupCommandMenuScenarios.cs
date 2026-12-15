using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// A group turning Enforcer's commands out of its / menu (Helpers/GroupCommandMenus; Daniel, 2026-12-15): an empty
    /// menu for that group, removed again when it turns them back on. Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class GroupCommandMenuScenarios
    {
        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static string GroupMenu(HarnessChat chat) => FakeTelegram.MenuKey(BotCommandScope.Chat(chat.ChatId), null);

        private static Task<long> HiddenRows(HarnessChat chat) => Scalar<long>(chat, "SELECT count(*) FROM group_command_menus");

        private static async Task<T> Scalar<T>(HarnessChat chat, string sql)
        {
            await using var connection = await chat.Database.OpenConnectionAsync();
            return await connection.ExecuteScalarAsync<T>(sql);
        }

        private static Message PrivateMenu(HarnessChat chat, HarnessUser admin) => new Message
        {
            Id = chat.Telegram.NextMessageId(),
            Chat = new Chat { Id = admin.Id, Type = ChatType.Private },
            From = HarnessChat.BotUser,
            Text = "Settings"
        };

        [TestMethod]
        public async Task AnAdminTurnsTheMenuOff_TheGroupGetsAnEmptyOne_AndOnAgainBringsTheNormalOneBack()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            await chat.SendAsync(admin, "/menu");
            var menu = chat.Telegram.SentMessages.Last(m => m.Chat.Id == admin.Id);
            await chat.PressDataAsync(admin, menu, $"openGroupMenu:{chat.ChatId}");
            var groupMenu = chat.Telegram.Accepted.Last(c => c.Method == "editMessageText" && c.ChatId == admin.Id);
            var markup = (InlineKeyboardMarkup)((Telegram.Bot.Requests.EditMessageTextRequest)groupMenu.Request).ReplyMarkup;
            var row = markup.InlineKeyboard.First(r => r.Any(b => b.CallbackData == $"menuCommandMenu:{chat.ChatId}")).ToArray();
            Assert.AreEqual($"menuinfo:{chat.ChatId}:CommandMenu", row[0].CallbackData, "named and explained like the others");
            Assert.AreEqual("✅", row[1].Text, "on for every group");
            Assert.IsFalse(chat.Telegram.CommandMenus.ContainsKey(GroupMenu(chat)));

            var shown = PrivateMenu(chat, admin);
            shown.ReplyMarkup = markup;
            await chat.PressDataAsync(admin, shown, row[1].CallbackData);

            Assert.IsFalse(GroupConfigs.For(chat.ChatId).Flag(ConfigFlag.CommandMenu));
            Assert.AreEqual(0, chat.Telegram.CommandMenus[GroupMenu(chat)].Length, "an empty menu of the group's own, at once");
            Assert.AreEqual(1, await HiddenRows(chat));

            await chat.AdvanceAsync(TimeSpan.FromSeconds(20));
            await chat.PressDataAsync(admin, shown, row[1].CallbackData);

            Assert.IsTrue(GroupConfigs.For(chat.ChatId).Flag(ConfigFlag.CommandMenu));
            Assert.IsFalse(chat.Telegram.CommandMenus.ContainsKey(GroupMenu(chat)), "removed: the normal menus show again");
            Assert.AreEqual(0, await HiddenRows(chat));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AChangeMadeThroughTheOtherEdition_IsCaughtUp_AndOnlyOnce()
        {
            await using var chat = await HarnessChat.StartAsync();
            var member = chat.Add("Member");
            await chat.SendAsync(member, "/rules"); // the group's config is imported on its first use
            // As the other edition's menu writes it: nothing tells this one.
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetFlag(ConfigFlag.CommandMenu, false));
            Assert.IsFalse(chat.Telegram.CommandMenus.ContainsKey(GroupMenu(chat)));

            await GroupCommandMenus.CatchUpAsync();
            Assert.AreEqual(0, chat.Telegram.CommandMenus[GroupMenu(chat)].Length);

            var calls = chat.Telegram.Calls.Count(c => c.Method is "setMyCommands" or "deleteMyCommands");
            await GroupCommandMenus.CatchUpAsync();
            Assert.AreEqual(calls, chat.Telegram.Calls.Count(c => c.Method is "setMyCommands" or "deleteMyCommands"), "nothing to do twice");

            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetFlag(ConfigFlag.CommandMenu, true));
            await GroupCommandMenus.CatchUpAsync();
            Assert.IsFalse(chat.Telegram.CommandMenus.ContainsKey(GroupMenu(chat)));
            Assert.AreEqual(0, await HiddenRows(chat));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AGroupTheBotIsNotIn_IsNotTriedAgain_UntilTheBotIsAdded()
        {
            await using var chat = await HarnessChat.StartAsync();
            var owner = chat.Add("Owner", MemberState.Creator);
            await chat.SendAsync(owner, "/rules");
            await GroupConfigs.ChangeAsync(chat.ChatId, ConfigChange.SetFlag(ConfigFlag.CommandMenu, false));
            chat.Telegram.SetBotRemoved(chat.ChatId);

            await GroupCommandMenus.CatchUpAsync();
            await GroupCommandMenus.CatchUpAsync();
            Assert.AreEqual(1, chat.Telegram.Calls.Count(c => c.Method == "setMyCommands"), "tried once, not every round");
            Assert.IsFalse(chat.Telegram.CommandMenus.ContainsKey(GroupMenu(chat)));

            chat.Telegram.SetBotRemoved(chat.ChatId, false);
            chat.Deliver(new Update
            {
                MyChatMember = new ChatMemberUpdated
                {
                    Chat = new Chat { Id = chat.ChatId, Type = ChatType.Supergroup, Title = chat.Title },
                    From = owner.ToUser(),
                    Date = chat.Clock.UtcNow,
                    OldChatMember = new ChatMemberLeft { User = HarnessChat.BotUser },
                    NewChatMember = new ChatMemberMember { User = HarnessChat.BotUser }
                }
            });
            await chat.SettleAsync();

            Assert.AreEqual(0, chat.Telegram.CommandMenus[GroupMenu(chat)].Length, "hidden once the bot is back");
            AssertNoErrors(chat);
        }
    }
}
