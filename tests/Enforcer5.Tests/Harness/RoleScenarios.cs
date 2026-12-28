using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// The lists that moved from Redis sets to PostgreSQL (rollout step 14), driven through their commands: /auth,
    /// /elevate, /blockelevate, /disablewatch, /adminoff, /reportoff, /pingme, /makelangadmin, /bangroup. Needs the test
    /// database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class RoleScenarios
    {
        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static async Task<long> Count(HarnessChat chat, string sql)
        {
            await using var connection = await chat.Database.OpenConnectionAsync();
            return await connection.ExecuteScalarAsync<long>(sql);
        }

        [TestMethod]
        public async Task TheCreatorAuthorizes_TheAuthorizedElevates_AndTheModeratorStaysElevated()
        {
            await using var chat = await HarnessChat.StartAsync();
            var creator = chat.Add("Creator", MemberState.Creator);
            var helper = chat.Add("Helper");
            var member = chat.Add("Member");

            await chat.SendAsync(creator, $"/auth {helper.Id}");
            Assert.IsTrue(await Roles.ContainsAsync(chat.ChatId, RoleList.Authorized, helper.Id));
            await chat.SendAsync(helper, $"/elevate {member.Id}");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Moderator).Length, "asked first");
            await PressElevateAsync(chat, helper, "bot");

            CollectionAssert.AreEqual(new[] { member.Id }, chat.RoleMembers(RoleList.Moderator));
            Assert.AreEqual(1L, await Count(chat, "SELECT count(*) FROM group_role_assignments WHERE role = 'moderator' AND revoked_at IS NULL"));
            // The Redis flag is only a cache now: without it the moderator is still elevated.
            chat.Keys[$"chat:{chat.ChatId}:adminses:{member.Id}"] = null;
            Assert.IsTrue(await Methods.IsGroupAdminAsync(member.Id, chat.ChatId));

            await chat.SendAsync(creator, $"/deelevate {member.Id}");
            await chat.SendAsync(creator, $"/deauth {helper.Id}");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Moderator).Length);
            Assert.IsFalse(await Methods.IsGroupAdminAsync(member.Id, chat.ChatId));
            Assert.IsFalse(await Roles.ContainsAsync(chat.ChatId, RoleList.Authorized, helper.Id));
            Assert.AreEqual(2L, await Count(chat, "SELECT count(*) FROM group_role_assignments WHERE revoked_at IS NOT NULL"),
                "both kept as ended periods");
            AssertNoErrors(chat);
        }

        private static string[] Choices(Telegram.Bot.Types.Message question) =>
            question.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Select(b => b.CallbackData.Split(':')[2]).ToArray();

        private static async Task PressElevateAsync(HarnessChat chat, HarnessUser who, string choice, Telegram.Bot.Types.Message question = null)
        {
            question ??= chat.LastBotMessage;
            await chat.PressDataAsync(who, question, question.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Single(b => b.CallbackData.EndsWith(":" + choice)).CallbackData);
        }

        [TestMethod]
        public async Task Elevate_InTelegramToo_AndDeelevateTakesItBack()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Telegram.BotCanPromote = true;
            var creator = chat.Add("Creator", MemberState.Creator);
            var helper = chat.Add("Helper");
            var member = chat.Add("Member");
            var other = chat.Add("Owner's admin", MemberState.Administrator);
            await chat.RoleAsync(RoleList.Authorized, helper.Id);

            await chat.SendAsync(helper, $"/elevate {member.Id}");
            var question = chat.LastBotMessage;
            CollectionAssert.AreEqual(new[] { "telegram", "bot", "no" }, Choices(question));
            await PressElevateAsync(chat, creator, "telegram", question);
            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, member.Id), "only who typed it");
            var yes = question.ReplyMarkup.InlineKeyboard.First().Single().CallbackData;
            await chat.PressDataAsync(helper, question, yes);
            await chat.PressDataAsync(helper, question, yes); // once
            Assert.AreEqual(MemberState.Administrator, chat.Telegram.GetMember(chat.ChatId, member.Id));
            CollectionAssert.AreEqual(new[] { member.Id }, chat.RoleMembers(RoleList.Moderator));
            var given = (Telegram.Bot.Requests.PromoteChatMemberRequest)chat.Telegram.Calls.Single(c => c.Method == "promoteChatMember").Request;
            Assert.IsTrue(given.CanManageChat && given.CanRestrictMembers && given.CanDeleteMessages);
            Assert.IsFalse(given.CanPromoteMembers || given.IsAnonymous || given.CanPinMessages, "not adding admins, nor what the bot lacks");
            StringAssert.Contains(chat.Telegram.Accepted.Last(c => c.Method == "editMessageText").Text, "Telegram: ✅");

            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            await chat.SendAsync(creator, $"/deelevate {member.Id}");
            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, member.Id));
            Assert.IsFalse(await Methods.IsGroupAdminAsync(member.Id, chat.ChatId));
            await chat.SendAsync(creator, $"/deelevate {other.Id}");
            Assert.AreEqual(MemberState.Administrator, chat.Telegram.GetMember(chat.ChatId, other.Id), "not made by the bot");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Elevate_CancelledExpiredOrRefused()
        {
            await using var chat = await HarnessChat.StartAsync();
            var creator = chat.Add("Creator", MemberState.Creator);
            var helper = chat.Add("Helper");
            var member = chat.Add("Member");
            await chat.RoleAsync(RoleList.Authorized, helper.Id);

            await chat.SendAsync(creator, $"/elevate {member.Id}");
            CollectionAssert.AreEqual(new[] { "bot", "no" }, Choices(chat.LastBotMessage), "the bot may not add admins");
            var asked = chat.LastBotMessage;
            var bot = asked.ReplyMarkup.InlineKeyboard.First().Single().CallbackData;
            await PressElevateAsync(chat, creator, "no");
            await chat.PressDataAsync(creator, asked, bot);
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Moderator).Length, "cancelled");

            await chat.SendAsync(creator, $"/elevate {member.Id}");
            await chat.AdvanceAsync(ElevationPrompt.WaitFor + TimeSpan.FromMinutes(1));
            await PressElevateAsync(chat, creator, "bot");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Moderator).Length, "expired");

            chat.Telegram.BotCanPromote = true;
            await chat.SendAsync(helper, $"/elevate {member.Id}");
            await Roles.SetAsync(chat.ChatId, RoleList.Authorized, helper.Id, false);
            await PressElevateAsync(chat, helper, "telegram");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Moderator).Length, "no longer authorized");

            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            await chat.SendAsync(creator, $"/elevate {member.Id}");
            chat.Telegram.BotCanPromote = false;
            await PressElevateAsync(chat, creator, "telegram");
            CollectionAssert.AreEqual(new[] { member.Id }, chat.RoleMembers(RoleList.Moderator), "in the bot all the same");
            StringAssert.Contains(chat.Telegram.Accepted.Last(c => c.Method == "editMessageText").Text, "Telegram: ❌");

            // Elevated already: nothing to ask, until Telegram can be added.
            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            var said = chat.Replies.Count;
            await chat.SendAsync(creator, $"/elevate {member.Id}");
            Assert.AreEqual(said, chat.Replies.Count);
            chat.Telegram.BotCanPromote = true;
            await chat.SendAsync(creator, $"/elevate {member.Id}");
            CollectionAssert.AreEqual(new[] { "telegram", "no" }, Choices(chat.LastBotMessage));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Elevate_FromTheAdminChat_IsAskedAndAnsweredThere()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Telegram.BotCanPromote = true;
            var admins = chat.Group(-1009990001, "Admins only");
            var creator = chat.Add("Creator", MemberState.Creator);
            var member = chat.Add("Member");
            chat.Telegram.SetMember(admins.ChatId, creator.Id, MemberState.Member);
            Enforcer5.Detection.AdminChats.Linked(chat.ChatId, admins.ChatId);
            await chat.SendAsync(member, "hello");
            var said = chat.Replies.Count;

            await admins.SendAsync(creator, $"/elevate {member.Id}");
            await PressElevateAsync(admins, creator, "telegram");
            Assert.AreEqual(MemberState.Administrator, chat.Telegram.GetMember(chat.ChatId, member.Id));
            CollectionAssert.AreEqual(new[] { member.Id }, chat.RoleMembers(RoleList.Moderator));
            Assert.AreEqual(said, chat.Replies.Count, "nothing in the group");
            Assert.AreEqual(admins.ChatId, chat.Telegram.Accepted.Last(c => c.Method == "editMessageText").ChatId);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AGlobalAdmin_ElevatesThemselves_AndRunsTheOwnersCommands_AMemberDoesNot()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Telegram.BotCanPromote = true;
            var global = chat.Add("Global", id: Enforcer5.Models.Constants.GlobalAdmins[0]);
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var other = chat.Add("Other");

            await chat.SendAsync(global, $"/elevate {global.Id}");
            CollectionAssert.AreEqual(new[] { "telegram", "bot", "no" }, Choices(chat.LastBotMessage));
            await PressElevateAsync(chat, global, "telegram");
            Assert.AreEqual(MemberState.Administrator, chat.Telegram.GetMember(chat.ChatId, global.Id));
            CollectionAssert.AreEqual(new[] { global.Id }, chat.RoleMembers(RoleList.Moderator));
            await chat.SendAsync(global, $"/deelevate {global.Id}");
            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, global.Id));

            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            await chat.SendAsync(global, $"/auth {other.Id}");
            CollectionAssert.AreEqual(new[] { other.Id }, chat.RoleMembers(RoleList.Authorized));
            await chat.SendAsync(global, $"/deauth {other.Id}");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Authorized).Length);
            await chat.SendAsync(global, $"/blockelevate {admin.Id}");
            CollectionAssert.AreEqual(new[] { admin.Id }, chat.RoleMembers(RoleList.ElevationBlocked));
            await chat.SendAsync(global, $"/unblockelevate {admin.Id}");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.ElevationBlocked).Length);

            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            var said = chat.Replies.Count;
            await chat.SendAsync(member, $"/elevate {member.Id}");
            await chat.SendAsync(member, $"/auth {member.Id}");
            await chat.SendAsync(admin, $"/elevate {admin.Id}");
            Assert.AreEqual(said, chat.Replies.Count, "nobody else elevates themselves");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Authorized).Length + chat.RoleMembers(RoleList.Moderator).Length);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AGlobalAdmin_UsesTheMenuItsButtonsAndDelete_AMemberDoesNot()
        {
            await using var chat = await HarnessChat.StartAsync();
            var global = chat.Add("Global", id: Enforcer5.Models.Constants.GlobalAdmins[0]);
            var member = chat.Add("Member");
            var post = await chat.SendAsync(member, "hello");

            await chat.SendAsync(member, "/menu");
            Assert.IsFalse(chat.Telegram.SentMessages.Any(m => m.Chat.Id == member.Id), "no menu for a member");
            await chat.SendAsync(global, "/menu");
            var menu = chat.Telegram.LastMessageTo(global.Id);
            Assert.IsNotNull(menu.ReplyMarkup, "the menu, in private");

            bool Enabled() => Enforcer5.Detection.DetectionSettings.For(chat.ChatId).Engine.For("image_nsfw").Enabled;
            var before = Enabled();
            await chat.PressDataAsync(member, menu, $"nsfwtoggle:{chat.ChatId}:images");
            Assert.AreEqual(before, Enabled(), "not by a member");
            await chat.PressDataAsync(global, menu, $"nsfwtoggle:{chat.ChatId}:images");
            Assert.AreEqual(!before, Enabled());

            await chat.SendAsync(global, "/d", replyTo: post);
            Assert.IsTrue(chat.Telegram.WasDeleted(chat.ChatId, post.MessageId));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ABlockedAdmin_CannotElevate()
        {
            await using var chat = await HarnessChat.StartAsync();
            var creator = chat.Add("Creator", MemberState.Creator);
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            chat.Telegram.BotCanPromote = true;

            await chat.SendAsync(creator, $"/blockelevate {admin.Id}");
            await chat.SendAsync(admin, $"/elevate {member.Id}");
            Assert.IsNull(chat.Keys[$"chat:{chat.ChatId}:adminses:{member.Id}"]);

            await chat.SendAsync(creator, $"/unblockelevate {admin.Id}");
            await chat.SendAsync(admin, $"/elevate {member.Id}");
            Assert.AreEqual("true", chat.Keys[$"chat:{chat.ChatId}:adminses:{member.Id}"], "for half an hour");
            Assert.IsFalse(chat.Telegram.Calls.Any(c => c.Method == "promoteChatMember"), "never in Telegram");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Moderator).Length, "not for good");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task AGroupsOldSets_AreImportedOnItsFirstUse_AndNeverWrittenAgain()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var exempt = chat.Add("Exempt");
            var subscriber = chat.Add("Subscriber");
            // Left in Redis before the deploy.
            chat.Keys.AddToSet($"chat:{chat.ChatId}:watch", exempt.Id.ToString());
            chat.Keys.AddToSet($"chat:{chat.ChatId}:tagall2", subscriber.Id.ToString());
            chat.Keys.AddToSet($"chat:{chat.ChatId}:adminOff", admin.Id.ToString());

            await chat.SendAsync(exempt, "hello");
            await chat.SettleAsync();

            CollectionAssert.AreEqual(new[] { exempt.Id }, chat.RoleMembers(RoleList.Exempt));
            CollectionAssert.AreEqual(new[] { subscriber.Id }, chat.RoleMembers(RoleList.PingMe));
            Assert.IsTrue(await Roles.ContainsAsync(chat.ChatId, RoleList.AdminReportsOff, admin.Id));
            Assert.AreEqual(1L, await Count(chat, $"SELECT count(*) FROM storage_imports WHERE name = 'roles:{chat.ChatId}'"));

            await chat.SendAsync(admin, $"/enablewatch {exempt.Id}");
            await chat.SendAsync(subscriber, "/unpingme");
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Exempt).Length);
            Assert.AreEqual(0, chat.RoleMembers(RoleList.PingMe).Length);
            CollectionAssert.AreEqual(new[] { exempt.Id.ToString() }, chat.Keys.Members($"chat:{chat.ChatId}:watch").ToArray(),
                "the old set is left as it was");

            // A restart reads PostgreSQL, and does not import the old sets again.
            await chat.CrashAndRestartAsync();
            Assert.AreEqual(0, chat.RoleMembers(RoleList.Exempt).Length);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Me_InPrivate_HasNoGroupSection_AndInAGroupItDoes()
        {
            await using var chat = await HarnessChat.StartAsync();
            var member = chat.Add("Member");
            string Last() => chat.Telegram.SentMessages.Last(m => m.Chat.Id == member.Id).Text;
            Task PrivateMe() => chat.PostAsync(new Telegram.Bot.Types.Message
            {
                Id = chat.Telegram.NextMessageId(),
                Chat = new Telegram.Bot.Types.Chat { Id = member.Id, Type = Telegram.Bot.Types.Enums.ChatType.Private },
                From = member.ToUser(), Date = Clock.UtcNow, Text = "/me"
            });

            await PrivateMe();
            Assert.AreEqual("Global user info", Last().Trim(), "nothing known: still a text Telegram accepts");

            chat.Hashes[$"ban:{member.Id}", "kick"] = "3";
            await PrivateMe();
            StringAssert.StartsWith(Last(), "Global user info\n");
            StringAssert.Contains(Last(), "3");
            Assert.IsFalse(Last().Contains("Info for group"), Last());

            await chat.SendAsync(member, "/me");
            StringAssert.Contains(Last(), "Info for group: Harness group");
            Assert.IsFalse(Last().Contains("Global user info"), Last());
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ReportBlockedMembers_AndAdminsWhoTurnedReportsOff()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var quiet = chat.Add("Quiet admin", MemberState.Administrator);
            var reporter = chat.Add("Reporter");
            var spammer = chat.Add("Spammer");
            var post = await chat.SendAsync(spammer, "spam");
            var mine = await chat.SendAsync(reporter, "me");

            await chat.SendAsync(admin, $"/adminoff {quiet.Id}");
            await chat.SendAsync(reporter, "@admin spam", replyTo: post);
            Assert.IsTrue(chat.Telegram.SentMessages.Any(m => m.Chat.Id == admin.Id), "the admin is told");
            Assert.IsFalse(chat.Telegram.SentMessages.Any(m => m.Chat.Id == quiet.Id), "not the one who turned it off");

            await chat.SendAsync(admin, "/reportoff", replyTo: mine);
            var before = chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id);
            await chat.SendAsync(reporter, "@admin again", replyTo: post);
            Assert.AreEqual(before, chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id), "blocked from reporting");
            Assert.AreEqual(1L, await Count(chat, "SELECT count(*) FROM group_user_preferences WHERE reports_blocked"));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task WhilePostgresIsDown_AChangeIsQueued_CountsAtOnce_AndIsWrittenOnceItIsBack()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            await chat.SendAsync(member, "hi"); // the group's old sets imported

            Enforcer5.Storage.PostgresStorage.UseForTests(null);
            try
            {
                await chat.SendAsync(admin, $"/disablewatch {member.Id}");
                Assert.AreEqual(1, Roles.Queued);
                Assert.IsTrue(await Roles.ContainsAsync(chat.ChatId, RoleList.Exempt, member.Id), "counts at once");
            }
            finally
            {
                Enforcer5.Storage.PostgresStorage.UseForTests(chat.Database);
            }
            Assert.AreEqual(0L, await Count(chat, "SELECT count(*) FROM group_user_preferences"));

            await Roles.DrainAsync();

            Assert.AreEqual(0, Roles.Queued);
            Assert.AreEqual(1L, await Count(chat, "SELECT count(*) FROM group_user_preferences WHERE watch_disabled"));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheGlobalLists_LanguageAdminsAndBannedGroups()
        {
            await using var chat = await HarnessChat.StartAsync();
            var dev = chat.Add("Dev", MemberState.Administrator, id: Enforcer5.Models.Constants.Devs[0]);
            var translator = chat.Add("Translator");
            var post = await chat.SendAsync(translator, "hi");
            await chat.RoleAsync(RoleList.LanguageAdmin, dev.Id); // only language admins make others

            await chat.SendAsync(dev, "/makelangadmin", replyTo: post);
            Assert.IsTrue(Methods.IsLangAdmin(translator.Id));
            Assert.AreEqual(2L, await Count(chat, "SELECT count(*) FROM global_role_assignments WHERE role = 'language_admin' AND revoked_at IS NULL"), "the dev and the translator");
            await chat.SendAsync(dev, "/removelangadmin", replyTo: post);
            Assert.IsFalse(Methods.IsLangAdmin(translator.Id));

            await chat.SendAsync(dev, $"/bangroup {translator.Id}");
            Assert.IsTrue(await Roles.ContainsAsync(0, RoleList.BotBanned, translator.Id));
            var replies = chat.Replies.Count;
            await chat.SendAsync(translator, "/rules");
            Assert.AreEqual(replies, chat.Replies.Count, "ignored");
            await chat.SendAsync(dev, $"/unbangroup {translator.Id}");
            Assert.IsFalse(await Roles.ContainsAsync(0, RoleList.BotBanned, translator.Id));
            AssertNoErrors(chat);
        }
    }
}
