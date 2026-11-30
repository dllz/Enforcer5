using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Kicks and mutes in the sanction history (PostgreSQL rollout step 5), driven through real
    /// commands and joins in a simulated group. Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class KickAndMuteScenarios
    {
        private sealed class Row
        {
            public string Kind { get; set; }
            public string Status { get; set; }
            public string Reason { get; set; }
            public long? ActorTelegramId { get; set; }
            public long TargetTelegramId { get; set; }
            public bool HasExpiry { get; set; }
            public bool Resolved { get; set; }
        }

        private static async Task<Row[]> Sanctions(HarnessChat chat)
        {
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<Row>(@"
SELECT s.kind AS Kind, s.status AS Status, s.reason AS Reason, actor.telegram_user_id AS ActorTelegramId,
       target.telegram_user_id AS TargetTelegramId, s.expires_at IS NOT NULL AS HasExpiry,
       s.resolved_at IS NOT NULL AS Resolved
FROM sanctions s
JOIN telegram_accounts target ON target.account_id = s.account_id
LEFT JOIN user_identity_links l ON l.user_id = s.actor_user_id AND l.unlinked_at IS NULL
LEFT JOIN telegram_accounts actor ON actor.account_id = l.account_id
ORDER BY s.sanction_id")).ToArray();
        }

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        [TestMethod]
        public async Task Kick_WithAReason_IsClosedAtOnce()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var message = await chat.SendAsync(member, "rude");

            await chat.SendAsync(admin, "/kick being rude", replyTo: message);

            Assert.AreEqual(MemberState.Left, chat.Telegram.GetMember(chat.ChatId, member.Id));
            var kick = (await Sanctions(chat)).Single();
            Assert.AreEqual(("kick", "completed", "being rude", (long?)admin.Id, member.Id, true),
                (kick.Kind, kick.Status, kick.Reason, kick.ActorTelegramId, kick.TargetTelegramId, kick.Resolved));
            var told = chat.Telegram.LastMessageTo(chat.ChatId);
            Assert.AreEqual($"<a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>) was removed from the group by <a href=\"tg://user?id={admin.Id}\">Admin</a> (<code>{admin.Id}</code>) (banned).\n<a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>) has been unbanned and can rejoin.",
                told.Text, "one message, replying to the command, instead of \"has been kicked by\"");
            var sent = chat.Telegram.Calls.Last(c => c.Method == "sendMessage" && c.ChatId == chat.ChatId).Request;
            Assert.IsNotNull(((Telegram.Bot.Requests.SendMessageRequest)sent).ReplyParameters, "a reply to the command");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Status_OfSomeoneStillBannedAfterAKick_SaysWhoKickedThem_AndThatTheUnbanDidNotHold()
        {
            // 2026-11-30: a member kicked on 2026-11-09 was still banned (Telegram applied the ban after the kick's unban,
            // fixed 2026-11-12), and /status said banned with no reason.
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var stranger = chat.Add("Stranger");
            await chat.SendAsync(admin, "/kick spam", replyTo: await chat.SendAsync(member, "rude"));
            chat.Telegram.SetMember(chat.ChatId, member.Id, MemberState.Kicked); // the ban came back
            chat.Telegram.SetMember(chat.ChatId, stranger.Id, MemberState.Kicked); // banned some other way

            await chat.SendAsync(admin, $"/status {member.Id}");
            var reply = chat.Replies.Last();
            StringAssert.Contains(reply, "is banned from this group");
            StringAssert.Contains(reply, $"Last on record: kicked on ");
            StringAssert.Contains(reply, $"by Admin ({admin.Id}), reason: spam.");
            StringAssert.Contains(reply, "/unban lets them back in");

            await chat.SendAsync(admin, $"/status {stranger.Id}");
            StringAssert.Contains(chat.Replies.Last(), "Enforcer has no ban of them on record here");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task KickMe_IsNotRecorded()
        {
            await using var chat = await HarnessChat.StartAsync();
            var member = chat.Add("Member");

            await chat.SendAsync(member, "/kickme");

            Assert.AreEqual(MemberState.Left, chat.Telegram.GetMember(chat.ChatId, member.Id));
            Assert.AreEqual(0, (await Sanctions(chat)).Length);
            Assert.AreEqual($"<a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>) was removed from the group (banned).\n<a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>) has been unbanned and can rejoin.",
                chat.Telegram.LastMessageTo(chat.ChatId).Text);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task KickMe_WhoseUnbanTelegramDoesNotTake_IsToldInTheGroupAndInPrivate()
        {
            await using var chat = await HarnessChat.StartAsync();
            var member = chat.Add("Member");
            chat.Telegram.IgnoreUnbans(chat.ChatId, int.MaxValue);

            await chat.SendAsync(member, "/kickme");
            Assert.AreEqual($"<a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>) was removed from the group (banned).", chat.Telegram.LastMessageTo(chat.ChatId).Text);
            await chat.AdvanceAsync(TimeSpan.FromMinutes(11));

            StringAssert.Contains(chat.Telegram.LastMessageTo(chat.ChatId).Text,
                $"<a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>) was removed from the group (banned).\nCould not unban <a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>)");
            StringAssert.Contains(chat.Telegram.LastMessageTo(member.Id).Text, "but the bot could not unban you");
            Assert.IsTrue(chat.Errors.Single().Contains("given up"));
        }

        // A member update in the group, as Telegram sends it for a ban (by an admin in the app, or by the bot).
        private static Telegram.Bot.Types.Update Banned(HarnessChat chat, Telegram.Bot.Types.User by, HarnessUser member) =>
            new Telegram.Bot.Types.Update
            {
                Id = 900000 + chat.Telegram.NextMessageId(),
                ChatMember = new Telegram.Bot.Types.ChatMemberUpdated
                {
                    Chat = new Telegram.Bot.Types.Chat { Id = chat.ChatId, Type = Telegram.Bot.Types.Enums.ChatType.Supergroup, Title = chat.Title },
                    From = by,
                    Date = chat.Clock.UtcNow,
                    OldChatMember = new Telegram.Bot.Types.ChatMemberLeft { User = member.ToUser() },
                    NewChatMember = new Telegram.Bot.Types.ChatMemberBanned { User = member.ToUser() }
                }
            };

        [TestMethod]
        public async Task KickMe_WhoseBanTelegramAppliesAfterTheUnban_IsFreedByItsCheck()
        {
            // Off Topic, 2026-11-08: "unbanned and can rejoin", yet banned for days.
            await using var chat = await HarnessChat.StartAsync();
            var member = chat.Add("Member");
            chat.Telegram.HoldBans(chat.ChatId);

            await chat.SendAsync(member, "/kickme");
            chat.Telegram.ApplyHeldBans(chat.ChatId);
            chat.Deliver(Banned(chat, HarnessChat.BotUser, member)); // the late ban's update, from the bot
            await chat.SettleAsync();
            await chat.AdvanceAsync(TimeSpan.FromSeconds(15));

            Assert.AreEqual(MemberState.Left, chat.Telegram.GetMember(chat.ChatId, member.Id), "free to come back");
            await chat.AdvanceAsync(TimeSpan.FromMinutes(6));
            Assert.AreEqual(MemberState.Left, chat.Telegram.GetMember(chat.ChatId, member.Id));
            Assert.AreEqual($"<a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>) was removed from the group (banned).\n<a href=\"tg://user?id={member.Id}\">Member</a> (<code>{member.Id}</code>) has been unbanned and can rejoin.",
                chat.Telegram.LastMessageTo(chat.ChatId).Text);
            Assert.AreEqual(0, (await Sanctions(chat)).Length);
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task KickMe_ThenABanInTheTelegramApp_TheBanStands()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            await chat.SendAsync(member, "/kickme");
            await chat.AdvanceAsync(TimeSpan.FromSeconds(5));

            chat.Telegram.SetBanned(chat.ChatId, member.Id);
            chat.Deliver(Banned(chat, admin.ToUser(), member));
            await chat.SettleAsync();
            await chat.AdvanceAsync(TimeSpan.FromMinutes(10));

            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, member.Id), "the admin's ban is not lifted");
            Assert.AreEqual(1, chat.Telegram.Calls.Count(c => c.Method == "unbanChatMember"));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task KickMe_ThenBan_TheBanStands()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            await chat.SendAsync(member, "/kickme");
            await chat.AdvanceAsync(TimeSpan.FromSeconds(5));

            await chat.SendAsync(admin, $"/ban {member.Id} spam");
            await chat.AdvanceAsync(TimeSpan.FromMinutes(10));

            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, member.Id));
            Assert.AreEqual(1, chat.Telegram.Calls.Count(c => c.Method == "unbanChatMember"));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task Mute_Tempmute_Unmute()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var message = await chat.SendAsync(member, "SHOUTING");

            await chat.SendAsync(admin, "/mute caps", replyTo: message);
            await chat.SendAsync(admin, "/tempmute 2h", replyTo: message);
            var rows = await Sanctions(chat);
            Assert.AreEqual(("mute", "revoked", "caps", (long?)admin.Id), (rows[0].Kind, rows[0].Status, rows[0].Reason, rows[0].ActorTelegramId));
            Assert.AreEqual(("tempmute", "active", "SHOUTING", true), (rows[1].Kind, rows[1].Status, rows[1].Reason, rows[1].HasExpiry));

            await chat.SendAsync(admin, "/unmute", replyTo: message);

            CollectionAssert.AreEqual(new[] { "revoked", "revoked" }, (await Sanctions(chat)).Select(r => r.Status).ToArray());
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task MuteOnJoin_IsRecordedAsEnforcers()
        {
            await using var chat = await HarnessChat.StartAsync();
            // Inverted in the settings: "no" means joiners are muted.
            chat.Hashes[$"chat:{chat.ChatId}:settings", "MuteOnJoin"] = "no";
            var joiner = new HarnessUser(424242, "Joiner");

            await chat.JoinAsync(joiner);

            var mute = (await Sanctions(chat)).Single();
            Assert.AreEqual(("mute", "active", "Mute On Join", (long?)null, joiner.Id),
                (mute.Kind, mute.Status, mute.Reason, mute.ActorTelegramId, mute.TargetTelegramId));
        }

        [TestMethod]
        public async Task MuteOnJoin_MutesEveryoneAddedAtOnce()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Hashes[$"chat:{chat.ChatId}:settings", "MuteOnJoin"] = "no";
            var adder = chat.Add("Adder");
            var added = Enumerable.Range(0, 5).Select(i => chat.Add($"Added{i}", MemberState.Left)).ToList();
            var join = chat.Join(added[0], addedBy: adder);
            foreach (var a in added) chat.Telegram.SetMember(chat.ChatId, a.Id, MemberState.Member);
            join.NewChatMembers = added.Select(a => a.ToUser()).ToArray();

            await chat.PostAsync(join);

            Assert.IsTrue(added.All(a => chat.Telegram.GetMember(chat.ChatId, a.Id) == MemberState.Restricted), "all five, not just the first");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task SomeoneTempbannedComingBackEarly_LeavesTheSchedule_AndOnlyTheirEntry()
        {
            await using var chat = await HarnessChat.StartAsync();
            var back = chat.Add("Back", MemberState.Left);
            var other = chat.Add("Other", MemberState.Kicked);
            var tempbans = Enforcer5.Data.Repositories.Tempbans;
            await tempbans.ScheduleAsync(chat.ChatId, back.Id, chat.Clock.UtcNow.AddDays(1), chat.Clock.UtcNow);
            await tempbans.ScheduleAsync(chat.ChatId, other.Id, chat.Clock.UtcNow.AddDays(2), chat.Clock.UtcNow);

            await chat.JoinAsync(back);

            CollectionAssert.AreEqual(new[] { other.Id }, (await chat.TempbansAsync()).Select(t => t.UserId).ToArray(),
                "their entry is gone, someone else's stays");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task MuteRefusedByTelegram_RecordsNothing()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var message = await chat.SendAsync(member, "hello");
            chat.Telegram.SetBotCanRestrict(chat.ChatId, false);

            await chat.SendAsync(admin, "/mute", replyTo: message);

            Assert.AreEqual(0, (await Sanctions(chat)).Length);
        }
    }
}
