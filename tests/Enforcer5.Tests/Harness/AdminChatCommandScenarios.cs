using System;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Detection;
using Enforcer5.Handlers;
using Enforcer5.Helpers;
using Enforcer5.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// A group's commands in its admin chat (Handlers/AdminChatCommands; Daniel, 2026-12-27): they act on the group and
    /// answer in the admin chat, a member is only acted on once confirmed, and the group sees the notice. Needs the test
    /// database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class AdminChatCommandScenarios
    {
        private const long AdminChatId = -1009990001;

        private sealed record Setup(HarnessChat Group, HarnessChat Chat, HarnessUser Admin, HarnessUser Helper, HarnessUser Member);

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static string S(HarnessChat chat, string key, params object[] args) =>
            Methods.GetLocaleString(Methods.GetGroupLanguage(chat.ChatId).Doc, key, args);

        /// <summary>The group's admin is a plain member of the admin chat; the helper is an admin of that chat only.</summary>
        private static async Task<Setup> SetUpAsync()
        {
            var group = await HarnessChat.StartAsync();
            var chat = group.Group(AdminChatId, "Admins only");
            var admin = group.Add("Boss", MemberState.Creator);
            var member = group.Add("Trouble", username: "trouble");
            var helper = chat.Add("Helper", MemberState.Administrator);
            group.Telegram.SetMember(AdminChatId, admin.Id, MemberState.Member);
            AdminChats.Linked(group.ChatId, AdminChatId);
            await group.SendAsync(admin, "hello");
            await group.SendAsync(member, "hello");
            await group.AdvanceAsync(TimeSpan.FromMinutes(2));
            return new Setup(group, chat, admin, helper, member);
        }

        private const long LogChannel = -1005550009;

        private static Message LastLog(Setup s) => s.Group.Telegram.SentMessages.Last(m => m.Chat.Id == LogChannel);

        /// <summary>Its Go to message button leads into the admin chat.</summary>
        private static void AssertLinksToAdminChat(Message log) =>
            StringAssert.StartsWith(log.ReplyMarkup?.InlineKeyboard.SelectMany(r => r).Single().Url, "https://t.me/c/" + AdminChatId.ToString()[4..] + "/", log.Text);

        private static async Task<Message> ConfirmAsync(Setup s, string command, string answer = "run")
        {
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1)); // not slowed down
            await s.Chat.SendAsync(s.Admin, command);
            var question = s.Chat.LastBotMessage;
            await s.Chat.PressDataAsync(s.Admin, question, Data(question, answer));
            await s.Group.AdvanceAsync(TimeSpan.FromSeconds(10));
            return question;
        }

        private static string Data(Message question, string answer) =>
            question.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Single(b => b.CallbackData.EndsWith(":" + answer)).CallbackData;

        [TestMethod]
        public async Task Status_IsTheGroups_AndAnsweredInTheAdminChat()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            var said = s.Group.Replies.Count;
            await s.Chat.SendAsync(s.Admin, $"/status {s.Member.Id}");
            StringAssert.Contains(s.Chat.LastBotMessage.Text, "Trouble");
            Assert.IsTrue(s.Group.Telegram.Calls.Any(c => c.Method == "getChatMember" && c.ChatId == s.Group.ChatId), "asked about the group");
            Assert.AreEqual(said, s.Group.Replies.Count, "nothing in the group");
            Assert.AreEqual(1, s.Chat.Replies.Count);

            // An answer that is edited: in the admin chat too.
            await s.Chat.SendAsync(s.Admin, "/setrules Be nice");
            Assert.AreEqual("Be nice", GroupConfigs.For(s.Group.ChatId).Text(ContentKind.Rules));
            Assert.IsTrue(string.IsNullOrEmpty(GroupConfigs.For(AdminChatId).Text(ContentKind.Rules)));
            Assert.IsTrue(s.Group.Telegram.Accepted.Any(c => c.Method == "editMessageText" && c.ChatId == AdminChatId));
            Assert.AreEqual(said, s.Group.Replies.Count);
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task ABan_IsAskedAbout_ThenDone_AndTheGroupIsTold()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await s.Chat.SendAsync(s.Admin, "/ban @trouble spamming");
            var question = s.Chat.LastBotMessage;
            StringAssert.Contains(question.Text, s.Group.Title);
            StringAssert.Contains(question.Text, s.Member.Id.ToString());
            Assert.AreEqual(MemberState.Member, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id), "not before the answer");
            var yes = Data(question, "run");

            // Only the admin who typed it.
            await s.Chat.PressDataAsync(s.Helper, question, Data(question, "run"));
            Assert.AreEqual(MemberState.Member, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));

            await s.Chat.PressDataAsync(s.Admin, question, yes);
            await s.Chat.PressDataAsync(s.Admin, question, yes); // once
            await s.Group.AdvanceAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(MemberState.Kicked, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));
            Assert.AreEqual(1, s.Group.Replies.Count(r => r.Contains("has been banned by")), "the notice in the group");
            Assert.AreEqual(1, s.Chat.Replies.Count(r => r.Contains("has been banned by")), "and in the admin chat");
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task CancelledOrExpired_NothingHappens()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await s.Chat.SendAsync(s.Admin, $"/ban {s.Member.Id}");
            var cancelled = s.Chat.LastBotMessage;
            var run = Data(cancelled, "run");
            await s.Chat.PressDataAsync(s.Admin, cancelled, Data(cancelled, "no"));
            await s.Chat.PressDataAsync(s.Admin, cancelled, run);
            await s.Chat.SendAsync(s.Admin, $"/ban {s.Member.Id}");
            var expired = s.Chat.LastBotMessage;
            await s.Group.AdvanceAsync(AdminChatCommands.WaitFor + TimeSpan.FromMinutes(1));
            await s.Chat.PressDataAsync(s.Admin, expired, Data(expired, "run"));
            await s.Group.AdvanceAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(MemberState.Member, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task WarnsMutesAndKicks_ActInTheGroup_AndAreSaidThere()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await ConfirmAsync(s, $"/warn {s.Member.Id}");
            Assert.AreEqual(1, s.Group.WarnCount(s.Member));
            Assert.AreEqual(0L, await Repositories.Warns.GetCountAsync(AdminChatId, WarnKind.Warn, s.Member.Id));
            Assert.IsTrue(s.Group.LastBotMessage.ReplyMarkup.InlineKeyboard.Any(), "with its buttons");
            Assert.IsNull(s.Group.LastBotMessage.ReplyToMessage);

            await ConfirmAsync(s, $"/mute {s.Member.Id}");
            Assert.AreEqual(MemberState.Restricted, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));
            StringAssert.Contains(s.Group.LastBotMessage.Text, "Trouble");
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            var before = s.Group.Replies.Count;
            await s.Chat.SendAsync(s.Admin, $"/unmute {s.Member.Id}");
            Assert.AreEqual(before + 1, s.Group.Replies.Count, "no question, and the group is told");

            await ConfirmAsync(s, $"/tempban {s.Member.Id} 2h");
            Assert.AreEqual(MemberState.Kicked, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));
            StringAssert.Contains(s.Group.LastBotMessage.Text, "has been banned for");
            StringAssert.Contains(s.Chat.LastBotMessage.Text, "has been banned for");
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            before = s.Group.Replies.Count;
            await s.Chat.SendAsync(s.Admin, $"/unban {s.Member.Id}");
            Assert.AreEqual(before + 1, s.Group.Replies.Count);

            s.Group.Telegram.SetMember(s.Group.ChatId, s.Member.Id, MemberState.Member);
            before = s.Group.Replies.Count;
            await ConfirmAsync(s, $"/kick {s.Member.Id}");
            Assert.AreEqual(before + 1, s.Group.Replies.Count);
            Assert.AreEqual(S(s.Group, "done"), s.Chat.LastBotMessage.Text);
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task Silently_TheGroupHearsNothing_TheAdminChatAndTheLogDo()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await GroupConfigs.ChangeAsync(s.Group.ChatId, ConfigChange.SetLogChat(LogChannel));
            var said = s.Group.Replies.Count;
            foreach (var command in new[] { "warn", "prewarn", "mute", "tempmute", "kick", "tempban", "ban" })
            {
                s.Group.Telegram.SetMember(s.Group.ChatId, s.Member.Id, MemberState.Member);
                var logged = s.Group.Telegram.SentMessages.Count(m => m.Chat.Id == LogChannel);
                var before = s.Chat.Replies.Count;
                await ConfirmAsync(s, $"/{command} {s.Member.Id}", "silent");
                await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
                Assert.AreEqual(said, s.Group.Replies.Count, $"/{command} in the group: {s.Group.Replies.LastOrDefault()}");
                Assert.AreEqual(before + 2, s.Chat.Replies.Count, $"/{command}: the question and the notice");
                StringAssert.Contains(s.Chat.LastBotMessage.Text, s.Member.Id.ToString(), command);
                Assert.IsTrue(s.Group.Telegram.SentMessages.Count(m => m.Chat.Id == LogChannel) > logged, $"/{command} logged");
                AssertLinksToAdminChat(LastLog(s));
            }
            Assert.AreEqual(MemberState.Kicked, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));
            Assert.IsFalse(s.Group.Telegram.Accepted.Any(c => c.Method == "editMessageText" && c.ChatId == s.Group.ChatId));
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task ASilentKickLeftBanned_IsSaidInTheAdminChatOnly()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            var said = s.Group.Replies.Count;
            s.Group.Telegram.IgnoreUnbans(s.Group.ChatId, 100000);
            await ConfirmAsync(s, $"/kick {s.Member.Id}", "silent");
            await s.Group.AdvanceAsync(TimeSpan.FromHours(2));
            Assert.AreEqual(MemberState.Kicked, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));
            Assert.AreEqual(said, s.Group.Replies.Count, s.Group.Replies.LastOrDefault());
            Assert.IsFalse(s.Group.Telegram.Accepted.Any(c => c.Method == "editMessageText" && c.ChatId == s.Group.ChatId));
            var failed = Methods.GetLocaleString(Methods.GetGroupLanguage(s.Group.ChatId).Doc, "kickUnbanFailedTimeout", "|").Split('|').OrderBy(t => t.Length).Last().Trim();
            Assert.IsTrue(s.Group.Telegram.Accepted.Any(c => c.ChatId == AdminChatId && c.Text?.Contains(failed[..15]) == true), "the admins hear of it");
        }

        [TestMethod]
        public async Task ASilentWarnsButtons_StaySilent_AlsoAfterARestart_AndAtTheLimit()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await GroupConfigs.ChangeAsync(s.Group.ChatId, ConfigChange.SetLogChat(LogChannel));
            var said = s.Group.Replies.Count;
            await ConfirmAsync(s, $"/warn {s.Member.Id}", "silent");
            var notice = s.Chat.LastBotMessage;
            await s.Group.CrashAndRestartAsync();
            AdminChats.Linked(s.Group.ChatId, AdminChatId);
            await s.Chat.PressAsync(s.Admin, notice, "removewarn:");
            Assert.AreEqual(0, s.Group.WarnCount(s.Member));
            Assert.AreEqual(said, s.Group.Replies.Count, "taken off as quietly");
            AssertLinksToAdminChat(LastLog(s));

            await Repositories.Warns.ApplyAsync(new WarnOp(s.Group.ChatId, s.Member.Id, WarnKind.Warn, WarnOperation.Add, 50));
            await ConfirmAsync(s, $"/warn {s.Member.Id}", "silent");
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            Assert.AreNotEqual(MemberState.Member, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id), "the limit");
            Assert.AreEqual(said, s.Group.Replies.Count);
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task OnlyWhatTheGroupIsToldAbout_CanBeSilent()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await s.Chat.SendAsync(s.Admin, "/resetSettings");
            Assert.AreEqual(2, s.Chat.LastBotMessage.ReplyMarkup.InlineKeyboard.Single().Count());
            await s.Chat.SendAsync(s.Admin, $"/kick {s.Member.Id}");
            Assert.AreEqual(3, s.Chat.LastBotMessage.ReplyMarkup.InlineKeyboard.Single().Count());
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task AKicksNotice_RepliesToNothingInTheGroup()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await ConfirmAsync(s, $"/kick {s.Member.Id}");
            Assert.IsNull(s.Group.LastBotMessage.ReplyToMessage, "the command's number is another message there");
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task CommandsAndJoins_AreLogged_WithALinkToTheAdminChat()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await GroupConfigs.ChangeAsync(s.Group.ChatId, ConfigChange.SetLogChat(LogChannel));
            await s.Chat.SendAsync(s.Admin, "/setrules Be nice");
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            AssertLinksToAdminChat(LastLog(s));

            var other = s.Group.Add("New account");
            await s.Group.SendAsync(other, "hello");
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(2));
            await s.Chat.SendAsync(s.Admin, $"/joinaccounts {s.Member.Id} {other.Id}");
            var preview = s.Chat.LastBotMessage;
            await s.Chat.PressAsync(s.Admin, preview, $"accjoin:{s.Group.ChatId}:{s.Member.Id}:{other.Id}:yes");
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            StringAssert.Contains(LastLog(s).Text, "/joinaccounts");
            AssertLinksToAdminChat(LastLog(s));
            await s.Chat.SendAsync(s.Admin, $"/unjoinaccounts {other.Id}");
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            StringAssert.Contains(LastLog(s).Text, "/unjoinaccounts");
            AssertLinksToAdminChat(LastLog(s));

            // Joined in the group: linked there.
            await s.Group.SendAsync(s.Admin, $"/joinaccounts {s.Member.Id} {other.Id}");
            await s.Group.PressAsync(s.Admin, s.Group.LastBotMessage, $"accjoin:{s.Group.ChatId}:{s.Member.Id}:{other.Id}:yes");
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            StringAssert.Contains(LastLog(s).ReplyMarkup.InlineKeyboard.Single().Single().Url, "/c/" + s.Group.ChatId.ToString()[4..] + "/");
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task ARefusal_IsSaidInTheAdminChat_NotTheGroup()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            var other = s.Group.Add("Other admin", MemberState.Administrator);
            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(2));
            var said = s.Group.Replies.Count;
            await ConfirmAsync(s, $"/ban {other.Id}");
            Assert.AreEqual(S(s.Group, "cannotbanadmin"), s.Chat.LastBotMessage.Text);
            Assert.AreEqual(said, s.Group.Replies.Count);
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task OnlyTheGroupsAdmins_AndAReplyNamesNobody()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await s.Chat.SendAsync(s.Helper, $"/unban {s.Member.Id}");
            Assert.AreEqual(S(s.Group, "userNotAdmin").Trim(), s.Chat.LastBotMessage.Text.Trim(), "admin of the chat only");
            // Anonymous in the admin chat: an admin of that chat, of the group or not nobody can tell.
            var anonymous = new HarnessUser(Decisions.AnonymousAdmin, "Group", "GroupAnonymousBot", IsBot: true);
            var asChat = s.Chat.Text(anonymous, $"/ban {s.Member.Id}");
            asChat.SenderChat = asChat.Chat;
            await s.Chat.PostAsync(asChat);
            Assert.AreEqual(S(s.Group, "userNotAdmin").Trim(), s.Chat.LastBotMessage.Text.Trim());
            var joining = s.Chat.Text(anonymous, $"/joinaccounts {s.Member.Id} {s.Admin.Id}");
            joining.SenderChat = joining.Chat;
            await s.Chat.PostAsync(joining);
            Assert.AreEqual(S(s.Group, "accRefused"), s.Chat.LastBotMessage.Text);

            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            var talk = await s.Chat.SendAsync(s.Helper, "what do you think?");
            foreach (var command in new[] { "/ban", "/warn", "/disablewatch" })
            {
                await s.Chat.SendAsync(s.Admin, command, replyTo: talk);
                Assert.AreEqual(S(s.Group, "UnableToGetID"), s.Chat.LastBotMessage.Text, command);
            }
            Assert.AreEqual(0, s.Group.RoleMembers(RoleList.Exempt).Length);
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task WithTwoGroups_TheAdminPicksOne()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            var second = s.Group.Group(-1009990002, "Second group");
            s.Group.Telegram.SetMember(second.ChatId, s.Admin.Id, MemberState.Administrator);
            s.Group.Telegram.SetMember(second.ChatId, s.Member.Id, MemberState.Member);
            await second.SendAsync(s.Admin, "hello");
            AdminChats.Linked(second.ChatId, AdminChatId);

            await s.Chat.SendAsync(s.Admin, $"/ban {s.Member.Id}");
            var question = s.Chat.LastBotMessage;
            Assert.AreEqual(2, question.ReplyMarkup.InlineKeyboard.Count());
            await s.Chat.PressDataAsync(s.Admin, question, Data(question, second.ChatId.ToString()));
            var edited = s.Group.Telegram.Accepted.Last(c => c.Method == "editMessageText" && c.ChatId == AdminChatId);
            StringAssert.Contains(edited.Text, "Second group");
            Assert.AreEqual(MemberState.Member, s.Group.Telegram.GetMember(second.ChatId, s.Member.Id), "still asked");
            var token = s.Group.Keys.Keys.Single(k => k.StartsWith("adminchat:cmd:")).Split(':')[2];
            await s.Chat.PressDataAsync(s.Admin, question, $"{AdminChatCommands.Trigger}:{token}:run");
            await s.Group.AdvanceAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(MemberState.Kicked, s.Group.Telegram.GetMember(second.ChatId, s.Member.Id));
            Assert.AreEqual(MemberState.Member, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task TheUserMenusButtons_WorkInTheAdminChat()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await s.Chat.SendAsync(s.Admin, $"/user {s.Member.Id}");
            var menu = s.Chat.LastBotMessage;
            var said = s.Group.Replies.Count;
            await s.Chat.PressAsync(s.Helper, menu, "userbuttonwarnuser:");
            Assert.AreEqual(0, s.Group.WarnCount(s.Member), "not by an admin of the chat only");
            await s.Chat.PressAsync(s.Admin, menu, "userbuttonwarnuser:");
            Assert.AreEqual(1, s.Group.WarnCount(s.Member));
            Assert.AreEqual(said + 1, s.Group.Replies.Count, "the group is told");
            Assert.AreEqual(AdminChatId, s.Group.Telegram.Accepted.Last(c => c.Method == "editMessageText").ChatId);
            await s.Chat.PressDataAsync(s.Admin, menu, $"userbuttonremwarns:{s.Group.ChatId}:{s.Member.Id}");
            Assert.AreEqual(0, s.Group.WarnCount(s.Member));
            await s.Chat.PressDataAsync(s.Admin, menu, $"userbuttonbanuser:{s.Group.ChatId}:{s.Member.Id}");
            await s.Group.AdvanceAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(MemberState.Kicked, s.Group.Telegram.GetMember(s.Group.ChatId, s.Member.Id));
            StringAssert.Contains(s.Group.LastBotMessage.Text, "has been banned by");
            AssertNoErrors(s.Group);
        }

        [TestMethod]
        public async Task AWarnRemovalsReason_IsAskedAndAnsweredInTheAdminChat()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            await Repositories.WarnReasons.SetModeAsync(s.Group.ChatId, WarnReasonMode.Warns);
            await Repositories.Warns.ApplyAsync(new WarnOp(s.Group.ChatId, s.Member.Id, WarnKind.Warn, WarnOperation.Add, 2));
            var said = s.Group.Replies.Count;
            await s.Chat.SendAsync(s.Admin, $"/removewarn {s.Member.Id}");
            var question = s.Chat.LastBotMessage;
            Assert.AreEqual(said, s.Group.Replies.Count, "the question is not for the group");
            Assert.AreEqual(2, s.Group.WarnCount(s.Member));
            await s.Chat.PressAsync(s.Admin, question, $"{WarnRemovals.ReasonCallback}:{s.Group.ChatId}:0");
            Assert.AreEqual(1, s.Group.WarnCount(s.Member));
            Assert.AreEqual(said + 1, s.Group.Replies.Count, "the result is");
            foreach (var chat in new[] { s.Group, s.Chat }) StringAssert.Contains(chat.LastBotMessage.Text, "removed a warn from"); // in both

            await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
            await s.Chat.SendAsync(s.Admin, $"/removewarn {s.Member.Id}");
            question = s.Chat.LastBotMessage;
            await s.Chat.SendAsync(s.Admin, "said sorry", replyTo: question);
            Assert.AreEqual(0, s.Group.WarnCount(s.Member));
            StringAssert.Contains(s.Group.LastBotMessage.Text, "said sorry");
            AssertNoErrors(s.Group);
        }

        /// <summary>
        /// Every command that runs on the group: none reports an error, changes the admin chat or answers in the group
        /// (the notices above aside).
        /// </summary>
        [TestMethod]
        public async Task EveryOtherCommand_AnswersInTheAdminChatOnly()
        {
            var s = await SetUpAsync();
            await using var _ = s.Group;
            var arguments = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["maxnl"] = "50", ["maxtl"] = "500", ["maxl"] = "20", ["temptime"] = "30", ["settempmutetime"] = "30", ["setabout"] = "About us",
                ["addrule"] = "Two", ["setrules"] = "One", ["setlink"] = "https://t.me/+abc", ["welcome"] = "Hello", ["addlogchannel"] = "-1005550001",
                ["filter"] = "list", ["block"] = "@gif", ["unblock"] = "@gif", ["testinline"] = "@gif", ["raidmode"] = "human",
                ["addwarnreason"] = "Spam", ["delwarnreason"] = "Spam", ["allowchannel"] = "-1005550002", ["disallowchannel"] = "-1005550002",
                ["trustbot"] = "@somebot", ["untrustbot"] = "@somebot"
            };
            var tellTheGroup = new[] { "ban", "tempban", "kick", "mute", "tempmute", "warn", "prewarn", "unban", "unmute", "raid", "resetwarns", "removewarn" };
            var ran = 0;
            foreach (var command in Bot.Commands.Where(c => !c.DevOnly && !c.GlobalAdminOnly && !c.UploadAdmin &&
                         !AdminChatCommands.Own.Contains(c.Trigger) && !AdminChatCommands.GroupOnly.Contains(c.Trigger) &&
                         !AdminChatCommands.Confirmed.Contains(c.Trigger) && !tellTheGroup.Contains(c.Trigger)).ToList())
            {
                await s.Group.AdvanceAsync(TimeSpan.FromMinutes(1));
                var argument = AdminChatCommands.NeedTarget.Contains(command.Trigger) ? s.Member.Id.ToString()
                    : arguments.TryGetValue(command.Trigger, out var given) ? given : null;
                var inGroup = s.Group.Replies.Count;
                await s.Chat.SendAsync(s.Admin, argument == null ? $"/{command.Trigger}" : $"/{command.Trigger} {argument}");
                Assert.AreEqual(0, s.Group.Errors.Count, $"/{command.Trigger}: {string.Join("\n", s.Group.Errors)}");
                Assert.AreEqual(inGroup, s.Group.Replies.Count, $"/{command.Trigger} said in the group: {s.Group.Replies.LastOrDefault()}");
                Assert.AreNotEqual(S(s.Group, "adminChatMode", s.Group.Title), s.Chat.Replies.LastOrDefault(), command.Trigger);
                ran++;
            }
            Assert.IsTrue(ran > 40, ran.ToString());
            foreach (RoleList list in RoleLists.GroupLists)
                Assert.AreEqual(0, Roles.Members(AdminChatId, list).Count, $"{list} of the admin chat");
            Assert.AreEqual(20, DetectionSettings.For(s.Group.ChatId).TextLength.MaxLines);
            Assert.AreNotEqual(20, DetectionSettings.For(AdminChatId).TextLength.MaxLines);
        }

        [TestMethod]
        public void EveryListedCommand_Exists()
        {
            Bot.BindHandlers();
            var known = Bot.Commands.Select(c => c.Trigger).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var trigger in AdminChatCommands.Own.Concat(AdminChatCommands.GroupOnly).Concat(AdminChatCommands.Confirmed)
                         .Concat(AdminChatCommands.NeedTarget))
                Assert.IsTrue(known.Contains(trigger), trigger);
        }
    }
}
