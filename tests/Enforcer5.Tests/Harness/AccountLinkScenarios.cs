using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Accounts;
using Enforcer5.Data;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Accounts that are one person in a group (Accounts/; Daniel, 2026-12-27): /joinaccounts, what a join carries over,
    /// undoing it, and the question to the admins when someone known seems to join with a new account. Needs the test
    /// database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class AccountLinkScenarios
    {
        private const long AdminChatId = -1009990001;

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static string S(HarnessChat chat, string key, params object[] args) =>
            Methods.GetLocaleString(Methods.GetGroupLanguage(chat.ChatId).Doc, key, args);

        private static Message Question(HarnessChat chat, HarnessUser admin) =>
            chat.Telegram.SentMessages.LastOrDefault(m => m.Chat.Id == admin.Id && m.ReplyMarkup?.InlineKeyboard
                .SelectMany(r => r).Any(b => b.CallbackData?.StartsWith(AccountSuggestions.Trigger) == true) == true);

        private static async Task<string[]> StatusesAsync(HarnessChat chat)
        {
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<string>("SELECT status FROM group_account_links ORDER BY link_id")).ToArray();
        }

        /// <summary>An admin, a member known for a while, and their new account, all seen in the group.</summary>
        private static async Task<(HarnessUser Admin, HarnessUser Old, HarnessUser New)> KnownAsync(HarnessChat chat)
        {
            var admin = chat.Add("Boss", MemberState.Administrator);
            var old = chat.Add("Alexander", username: "alexander");
            await chat.SendAsync(admin, "hello");
            await chat.SendAsync(old, "hello");
            chat.Hashes[$"{chat.ChatId}:users:{old.Id}", "msgs"] = "5000";
            await chat.AdvanceAsync(TimeSpan.FromDays(10));
            var @new = chat.Add("Someone");
            await chat.SendAsync(@new, "hi, it is me");
            await chat.AdvanceAsync(TimeSpan.FromMinutes(2));
            return (admin, old, @new);
        }

        [TestMethod]
        public async Task JoiningByReply_ShowsWhatItDoes_ThenCarriesWarnsAndTrust_NotRoles_AndCanBeUndone()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, old, @new) = await KnownAsync(chat);
            await Repositories.Warns.ApplyAsync(new WarnOp(chat.ChatId, old.Id, WarnKind.Warn, WarnOperation.Add, 2));
            await Repositories.Warns.ApplyAsync(new WarnOp(chat.ChatId, @new.Id, WarnKind.Warn, WarnOperation.Add, 1));
            await chat.RoleAsync(RoleList.Authorized, old.Id);
            Assert.AreEqual(TrustLevel.New, await MemberTrust.OfAsync(chat.ChatId, @new.Id));
            var said = await chat.SendAsync(@new, "my old account is gone");

            await chat.SendAsync(admin, "/joinaccounts @alexander", replyTo: said);
            var preview = chat.LastBotMessage;
            StringAssert.Contains(preview.Text, "/auth");
            Assert.IsTrue(preview.Text.IndexOf(old.Id.ToString()) < preview.Text.IndexOf(@new.Id.ToString()), "the less active one is the old one");
            Assert.AreEqual(1, chat.WarnCount(@new), "nothing before the confirmation");

            await chat.PressAsync(admin, preview, $"accjoin:{chat.ChatId}:{old.Id}:{@new.Id}:yes");
            Assert.AreEqual(3, chat.WarnCount(@new));
            Assert.AreEqual(TrustLevel.Established, await MemberTrust.OfAsync(chat.ChatId, @new.Id));
            CollectionAssert.AreEqual(new[] { old.Id }, chat.RoleMembers(RoleList.Authorized), "roles stay where they were");
            await chat.SendAsync(admin, $"/user {@new.Id}");
            StringAssert.Contains(chat.LastBotMessage.Text, "Same person as");
            var before = chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id);
            await chat.SendAsync(admin, $"/history {@new.Id}");
            Assert.AreEqual(before + 2, chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id), "both accounts' history");

            // Pressed again, or joined the other way round: refused, nothing counted twice.
            await chat.PressDataAsync(admin, preview, $"accjoin:{chat.ChatId}:{old.Id}:{@new.Id}:yes");
            await chat.PressDataAsync(admin, preview, $"accjoin:{chat.ChatId}:{@new.Id}:{old.Id}:yes");
            Assert.AreEqual(3, chat.WarnCount(@new));
            Assert.AreEqual(2, chat.WarnCount(old));

            await chat.CrashAndRestartAsync();
            Assert.AreEqual(TrustLevel.Established, await MemberTrust.OfAsync(chat.ChatId, @new.Id), "kept over a restart");

            await chat.SendAsync(admin, $"/unjoinaccounts {old.Id}");
            Assert.AreEqual(1, chat.WarnCount(@new));
            Assert.AreEqual(2, chat.WarnCount(old));
            Assert.AreEqual(TrustLevel.New, await MemberTrust.OfAsync(chat.ChatId, @new.Id));
            CollectionAssert.AreEqual(new[] { "undone" }, await StatusesAsync(chat));
            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            await chat.SendAsync(admin, $"/unjoinaccounts {old.Id}");
            Assert.AreEqual(S(chat, "accNotJoined"), chat.LastBotMessage.Text);

            // And again: the warns are added again, once.
            await chat.SendAsync(admin, $"/joinaccounts {@new.Id} {old.Id}");
            await chat.PressAsync(admin, chat.LastBotMessage, $"accjoin:{chat.ChatId}:{old.Id}:{@new.Id}:yes");
            Assert.AreEqual(3, chat.WarnCount(@new));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task OnlyInThisGroup_ByItsAdmins_AndBothSeenHere()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, old, @new) = await KnownAsync(chat);
            var other = chat.Group(-1009990002);
            var otherAdmin = other.Add("Other boss", MemberState.Administrator);
            chat.Telegram.SetMember(other.ChatId, old.Id, MemberState.Member);
            await other.SendAsync(old, "hello");
            await other.SendAsync(otherAdmin, "hello");
            await chat.AdvanceAsync(TimeSpan.FromMinutes(2));
            chat.Hashes[$"{other.ChatId}:users:{old.Id}", "msgs"] = "5000";

            // The new account was never seen in the other group.
            await other.SendAsync(otherAdmin, $"/joinaccounts {old.Id} {@new.Id}");
            Assert.AreEqual(S(other, "accRefused"), other.LastBotMessage.Text);
            // Its admin has no say here, whatever the button's data says; nor has a member.
            await other.PressDataAsync(otherAdmin, other.LastBotMessage, $"accjoin:{chat.ChatId}:{old.Id}:{@new.Id}:yes");
            await chat.SendAsync(@new, $"/joinaccounts {old.Id} {@new.Id}");
            await chat.PressDataAsync(@new, chat.LastBotMessage, $"accjoin:{chat.ChatId}:{old.Id}:{@new.Id}:yes");
            Assert.AreEqual(0, (await StatusesAsync(chat)).Length);

            await chat.SendAsync(admin, "/joinaccounts");
            Assert.AreEqual(S(chat, "accUsage"), chat.LastBotMessage.Text);
            await chat.SendAsync(admin, $"/joinaccounts {old.Id} @nobodyknows");
            StringAssert.Contains(chat.LastBotMessage.Text, "Unable to get the users ID");

            // Turned round by the admin, then cancelled, then joined: this group only.
            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            await chat.SendAsync(admin, $"/joinaccounts {old.Id} {@new.Id}");
            var preview = chat.LastBotMessage;
            await chat.PressAsync(admin, preview, $"accjoin:{chat.ChatId}:{@new.Id}:{old.Id}:turn");
            await chat.PressDataAsync(admin, preview, $"accjoin:{chat.ChatId}:{@new.Id}:{old.Id}:no");
            Assert.AreEqual(0, (await StatusesAsync(chat)).Length);
            await chat.PressDataAsync(admin, preview, $"accjoin:{chat.ChatId}:{old.Id}:{@new.Id}:yes");
            Assert.AreEqual(TrustLevel.Established, await MemberTrust.OfAsync(chat.ChatId, @new.Id));
            Assert.AreEqual(TrustLevel.New, await MemberTrust.OfAsync(other.ChatId, @new.Id));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task InTheAdminChat_TheGroupsAdminsJoinAccountsOfTheGroup()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, old, @new) = await KnownAsync(chat);
            var adminChat = chat.Group(AdminChatId, "Admins only");
            chat.Telegram.SetMember(AdminChatId, admin.Id, MemberState.Member); // no admin of the chat itself
            var helper = adminChat.Add("Helper", MemberState.Administrator); // admin of the chat, not of the group
            AdminChats.Linked(chat.ChatId, AdminChatId);

            await adminChat.SendAsync(helper, $"/joinaccounts {old.Id} {@new.Id}");
            Assert.AreEqual(S(chat, "accRefused"), adminChat.LastBotMessage.Text);
            await adminChat.SendAsync(admin, $"/joinaccounts {old.Id} {@new.Id}");
            await adminChat.PressDataAsync(helper, adminChat.LastBotMessage, $"accjoin:{chat.ChatId}:{old.Id}:{@new.Id}:yes");
            Assert.AreEqual(0, (await StatusesAsync(chat)).Length);
            await adminChat.PressAsync(admin, adminChat.LastBotMessage, $"accjoin:{chat.ChatId}:{old.Id}:{@new.Id}:yes");
            CollectionAssert.AreEqual(new[] { "joined" }, await StatusesAsync(chat));
            await adminChat.SendAsync(admin, $"/unjoinaccounts {@new.Id}");
            CollectionAssert.AreEqual(new[] { "undone" }, await StatusesAsync(chat));

            // With a second group both were seen in: which one is asked.
            var second = chat.Group(-1009990002, "Second group");
            foreach (var user in new[] { admin, old, @new })
            {
                chat.Telegram.SetMember(second.ChatId, user.Id, user.Id == admin.Id ? MemberState.Administrator : MemberState.Member);
                await second.SendAsync(user, "hello");
            }
            AdminChats.Linked(second.ChatId, AdminChatId);
            await chat.AdvanceAsync(TimeSpan.FromMinutes(2));
            await adminChat.SendAsync(admin, $"/joinaccounts {old.Id} {@new.Id}");
            var choice = adminChat.LastBotMessage;
            Assert.AreEqual(2, choice.ReplyMarkup.InlineKeyboard.Count());
            await adminChat.PressAsync(admin, choice, $"accjoin:{second.ChatId}:");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ADeletedAccountsUsername_OnANewAccount_AsksTheAdmins_AndTheirAnswerJoins()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, old, _) = await KnownAsync(chat);
            chat.Add("", MemberState.Left, id: old.Id); // deleted: no name left
            var back = chat.Add("Totally different", username: "Alexander");
            await chat.JoinAsync(back);
            chat.Deliver(chat.MemberJoined(back));
            await chat.CompleteAsync();

            Assert.AreEqual(1, chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id && m.Text.Contains("●●●")), "asked once");
            var question = Question(chat, admin);
            StringAssert.Contains(question.Text, "✅ Same username");
            StringAssert.Contains(question.Text, "➖ Same name");
            StringAssert.Contains(question.Text, "✅ Old account deleted");
            CollectionAssert.AreEqual(new[] { "suggested" }, await StatusesAsync(chat));
            Assert.AreEqual(TrustLevel.New, await MemberTrust.OfAsync(chat.ChatId, back.Id), "nothing joins by itself");

            await chat.CrashAndRestartAsync();
            await chat.PressAsync(admin, question, "accsug:" + $"{chat.ChatId}:{old.Id}:{back.Id}:yes");
            CollectionAssert.AreEqual(new[] { "joined" }, await StatusesAsync(chat));
            Assert.AreEqual(TrustLevel.Established, await MemberTrust.OfAsync(chat.ChatId, back.Id));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task NotTheSame_IsRemembered_AndBanBansTheNewAccountOnly()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, old, _) = await KnownAsync(chat);
            var second = chat.Add("Other", username: "alexander");
            await chat.JoinAsync(second);
            await chat.PressAsync(admin, Question(chat, admin), $"accsug:{chat.ChatId}:{old.Id}:{second.Id}:no");
            CollectionAssert.AreEqual(new[] { "declined" }, await StatusesAsync(chat));
            var asked = chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id);
            await chat.AdvanceAsync(TimeSpan.FromDays(61));
            await chat.JoinAsync(second);
            Assert.AreEqual(asked, chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id), "never asked again");

            var third = chat.Add("Third", username: "alexander");
            await chat.JoinAsync(third);
            await chat.PressAsync(admin, Question(chat, admin), $"accsug:{chat.ChatId}:");
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Ban_BansTheNewAccount_AndJoinsNothing()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, old, _) = await KnownAsync(chat);
            var back = chat.Add("Alexander", username: "alexander");
            await chat.JoinAsync(back);
            await chat.PressAsync(admin, Question(chat, admin), $"accsug:{chat.ChatId}:{old.Id}:{back.Id}:ban");
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, back.Id));
            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, old.Id));
            CollectionAssert.AreEqual(new[] { "suggested" }, await StatusesAsync(chat));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ANameOfSomeoneStillActive_AsksNothing()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, old, _) = await KnownAsync(chat);
            await chat.SendAsync(old, "still here");
            await chat.AdvanceAsync(TimeSpan.FromMinutes(2));
            await chat.JoinAsync(chat.Add("Alexander"));
            Assert.IsNull(Question(chat, admin));
            Assert.AreEqual(0, (await StatusesAsync(chat)).Length);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public void TheRule_UsernameThenDeletedThenGone_NeverASpecialGamesName()
        {
            var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
            EarlierAccount Account(bool username = false, bool name = true, double held = 30, int holders = 1, double silentDays = 1, long messages = 500) =>
                new(new GroupAccount(1, false, now.AddDays(-60), now.AddDays(-silentDays), false, false, messages, "Rudolph", null),
                    username, name, TimeSpan.FromDays(held), holders);
            int Judge(EarlierAccount account, int letters = 7, bool deleted = false, bool left = false, bool banned = false, bool admin = false) =>
                AccountSuggestions.Judge(account, new AccountSuggestions.Standing(deleted, left, banned, admin), letters, now);

            Assert.AreEqual(3, Judge(Account(username: true, name: false, messages: 0)));
            Assert.AreEqual(2, Judge(Account(held: 1, holders: 3, messages: 1), letters: 4, deleted: true));
            Assert.AreEqual(1, Judge(Account(), left: true));
            Assert.AreEqual(1, Judge(Account(), banned: true));
            Assert.AreEqual(1, Judge(Account(silentDays: 14)));
            Assert.AreEqual(0, Judge(Account()), "still active");
            Assert.AreEqual(0, Judge(Account(held: 1), left: true), "a name for one evening");
            Assert.AreEqual(0, Judge(Account(holders: 2), left: true), "a common name");
            Assert.AreEqual(0, Judge(Account(), letters: 5, left: true), "a short name");
            Assert.AreEqual(0, Judge(Account(messages: 3), left: true), "nobody the group knew");
            Assert.AreEqual(0, Judge(Account(silentDays: 30), admin: true), "an admin: name impersonation is Detection's");
        }
    }
}
