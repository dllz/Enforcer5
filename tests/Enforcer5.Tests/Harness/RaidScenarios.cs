using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Enforcer5.Raids;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Requests;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Raids against a simulated group: detection, human and auto mode, /raid, locking and unlocking,
    /// quarantine, bans, link reports, and all of it under 429 storms, lost rights and a crash.
    /// Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [TestCategory("Raid")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class RaidScenarios
    {
        private static void AssertOnly429s(HarnessChat chat)
        {
            var other = chat.Errors.Where(e => !e.Contains("Too Many Requests")).ToList();
            Assert.AreEqual(0, other.Count, "Errors reported:\n" + string.Join("\n", other));
        }

        private static List<HarnessUser> Regulars(HarnessChat chat, int count)
        {
            var regulars = new List<HarnessUser>();
            for (var i = 0; i < count; i++)
            {
                var r = chat.Add($"Regular{i}");
                chat.Hashes[$"{chat.ChatId}:users:{r.Id}", "msgs"] = "800";
                regulars.Add(r);
            }
            return regulars;
        }

        /// <summary>
        /// <paramref name="count"/> accounts join, one every <paramref name="every"/>, each posting
        /// the same picture a few seconds later. Joins as service messages, or as member updates
        /// through an invite link when <paramref name="viaLink"/>.
        /// </summary>
        private static async Task<List<HarnessUser>> RaidAsync(HarnessChat chat, int count, TimeSpan every, bool viaLink = false,
            string picture = "scam-picture", string prefix = "Raider")
        {
            var raiders = new List<HarnessUser>();
            for (var i = 0; i < count; i++)
            {
                var raider = chat.Add($"{prefix}{i}", MemberState.Left);
                raiders.Add(raider);
                if (viaLink) chat.Deliver(chat.MemberJoined(raider, "https://t.me/+leaked", "old link"));
                else chat.Deliver(chat.Join(raider));
                await chat.AdvanceAsync(every);
                chat.Deliver(chat.Photo(raider, uniqueId: picture, caption: "FREE crypto t.me/scam"));
            }
            await chat.AdvanceAsync(TimeSpan.FromSeconds(5));
            return raiders;
        }

        private static bool Locked(HarnessChat chat) => chat.Telegram.ChatPermissions(chat.ChatId)?.CanSendMessages == false;

        [TestMethod]
        public async Task HumanMode_ARaid_TagsTheAdminsAndWaits_ThenDoesWhatTheyChose()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var regulars = Regulars(chat, 5);

            var raiders = await RaidAsync(chat, 20, TimeSpan.FromSeconds(2));

            var alert = chat.Telegram.SentMessages.Last(m => m.Chat.Id == chat.ChatId && m.Text?.Contains("Possible raid") == true);
            StringAssert.Contains(alert.Text, $"tg://user?id={admin.Id}", "the admins are tagged");
            Assert.IsTrue(raiders.All(r => chat.Telegram.GetMember(chat.ChatId, r.Id) == MemberState.Member), "nothing done before they decide");
            Assert.IsFalse(Locked(chat));
            var styles = alert.ReplyMarkup.InlineKeyboard.SelectMany(r => r).ToDictionary(b => b.CallbackData.Split(':')[2], b => b.Style);
            Assert.AreEqual(KeyboardButtonStyle.Primary, styles["lock"]);
            Assert.AreEqual(KeyboardButtonStyle.Danger, styles["ban"]);
            Assert.IsNull(styles["mute"]);
            Assert.IsNull(styles["ignore"]);

            await chat.PressAsync(admin, alert, $"raid:{chat.ChatId}:lock");
            await chat.AdvanceAsync(TimeSpan.FromSeconds(30));

            Assert.IsTrue(Locked(chat), "the door is closed");
            Assert.IsTrue(raiders.All(r => chat.Telegram.GetMember(chat.ChatId, r.Id) == MemberState.Kicked), "every raider banned");
            Assert.IsTrue(raiders.All(r => chat.Telegram.MessagesFrom(chat.ChatId, r.Id).Count == 0), "and their posts gone");
            Assert.IsTrue(regulars.All(r => chat.Telegram.GetMember(chat.ChatId, r.Id) == MemberState.Member), "no regular touched");

            // A late joiner is muted on arrival.
            var late = chat.Add("Late", MemberState.Left);
            chat.Deliver(chat.Join(late));
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(MemberState.Restricted, chat.Telegram.GetMember(chat.ChatId, late.Id));

            // Ten quiet minutes later it is over and the group is open again.
            await chat.AdvanceAsync(TimeSpan.FromMinutes(11));
            Assert.IsFalse(Locked(chat), "permissions put back");
            Assert.IsNull(RaidGuard.IncidentIn(chat.ChatId));
            Assert.IsTrue(chat.Replies.Any(r => r.Contains("Raid mode is over")));
            Assert.AreEqual(0, chat.Telegram.LimitRefusals.Count, "never over Telegram's limits");
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task GlobalAdminsAndElevatedMembers_AreNeverMutedOrBanned()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var global = chat.Add("Global", MemberState.Left, id: Enforcer5.Models.Constants.GlobalAdmins[0]);
            var elevated = chat.Add("Elevated", MemberState.Left);
            var halfHour = chat.Add("Half hour", MemberState.Left);
            var plain = chat.Add("Plain", MemberState.Left);
            var during = chat.Add("Elevated later");
            await chat.RoleAsync(Enforcer5.Data.RoleList.Moderator, elevated.Id);
            chat.Keys[$"chat:{chat.ChatId}:adminses:{halfHour.Id}"] = "true";

            // A suspect before the raid (the same spam as others), elevated before it is turned on.
            var early = Enumerable.Range(0, 4).Select(i => chat.Add($"Early {i}")).ToList();
            foreach (var user in early.Append(during)) chat.Deliver(chat.Text(user, "https://spam.example/first come and get your prize"));
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            await chat.RoleAsync(Enforcer5.Data.RoleList.Moderator, during.Id);
            await chat.SendAsync(admin, "/raid");
            await chat.AdvanceAsync(TimeSpan.FromSeconds(20));
            Assert.IsTrue(early.All(e => chat.Telegram.GetMember(chat.ChatId, e.Id) == MemberState.Kicked), "the other suspects");
            foreach (var user in new[] { global, elevated, halfHour, plain }) chat.Deliver(chat.Join(user));
            await chat.AdvanceAsync(TimeSpan.FromSeconds(20));
            Assert.AreEqual(MemberState.Restricted, chat.Telegram.GetMember(chat.ChatId, plain.Id), "raid mode is working");

            var spammers = Enumerable.Range(0, 6).Select(i => chat.Add($"Spammer {i}")).ToList();
            foreach (var user in spammers.Concat(new[] { global, elevated, halfHour, during }))
                chat.Deliver(chat.Text(user, "https://spam.example/win everyone gets a prize today"));
            await chat.AdvanceAsync(TimeSpan.FromSeconds(30));
            Assert.IsTrue(spammers.Any(s => chat.Telegram.GetMember(chat.ChatId, s.Id) == MemberState.Kicked), "spammers are banned");
            foreach (var user in new[] { global, elevated, halfHour, during })
                Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, user.Id), user.FirstName);
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task ALockedRaid_IsEndedFromItsButton_ByAGlobalAdminOrAnElevatedMember_NotByAMember()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var global = chat.Add("Global", id: Enforcer5.Models.Constants.GlobalAdmins[0]);
            var elevated = chat.Add("Elevated");
            var member = chat.Add("Member");
            await chat.RoleAsync(Enforcer5.Data.RoleList.Moderator, elevated.Id);
            foreach (var ender in new[] { global, elevated })
            {
                await chat.SendAsync(admin, "/raid");
                await chat.AdvanceAsync(TimeSpan.FromSeconds(20));
                Assert.IsTrue(Locked(chat));
                var notice = chat.Telegram.SentMessages.Last(m => m.Chat.Id == chat.ChatId &&
                    m.ReplyMarkup?.InlineKeyboard.SelectMany(r => r).Any(b => b.CallbackData?.Contains(":end:") == true) == true);
                await chat.PressAsync(member, notice, $"raid:{chat.ChatId}:end");
                Assert.IsNotNull(RaidGuard.IncidentIn(chat.ChatId), "not by a member");
                StringAssert.Contains(chat.Telegram.Calls.Last(c => c.Method == "answerCallbackQuery").Text, "not an admin");
                await chat.PressAsync(ender, notice, $"raid:{chat.ChatId}:end");
                await chat.AdvanceAsync(TimeSpan.FromSeconds(20));
                Assert.IsNull(RaidGuard.IncidentIn(chat.ChatId), ender.FirstName);
                Assert.IsFalse(Locked(chat), "open again");
                await chat.AdvanceAsync(TimeSpan.FromMinutes(1));
            }
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task AutoMode_ActsAtOnce_EvenWhileEveryMessageIsRateLimited()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Add("Admin", MemberState.Administrator);
            RaidGuard.SetMode(chat.ChatId, RaidMode.Auto);
            Regulars(chat, 3);
            chat.Telegram.StartMessageStorm(TimeSpan.FromMinutes(5), retryAfter: 300);

            var raiders = await RaidAsync(chat, 25, TimeSpan.FromSeconds(1));
            await chat.AdvanceAsync(TimeSpan.FromSeconds(30));

            Assert.IsTrue(Locked(chat));
            Assert.IsTrue(raiders.All(r => chat.Telegram.GetMember(chat.ChatId, r.Id) is MemberState.Kicked or MemberState.Restricted),
                "every raider banned or muted while not a single message could be posted");
            Assert.AreEqual(0, raiders.Sum(r => chat.Telegram.MessagesFrom(chat.ChatId, r.Id).Count(_ => chat.Telegram.GetMember(chat.ChatId, r.Id) == MemberState.Kicked)));
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task ARaidThroughAFullStorm_IsDealtWithWhenItEnds_NothingLost()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Add("Admin", MemberState.Administrator);
            RaidGuard.SetMode(chat.ChatId, RaidMode.Auto);
            chat.Telegram.StartStorm(c => FakeTelegram.IsMessage(c.Method) || FakeTelegram.IsModeration(c.Method),
                TimeSpan.FromMinutes(5), retryAfter: 120);

            var raiders = await RaidAsync(chat, 20, TimeSpan.FromSeconds(1));
            Assert.IsFalse(Locked(chat), "Telegram refuses everything for now");

            await chat.AdvanceAsync(TimeSpan.FromMinutes(7));

            Assert.IsTrue(Locked(chat), "locked as soon as Telegram let us");
            Assert.IsTrue(raiders.All(r => chat.Telegram.GetMember(chat.ChatId, r.Id) is MemberState.Kicked or MemberState.Restricted));
            Assert.AreEqual(0, Enforcer5.Enforcement.EnforcementQueue.CountIn(chat.ChatId), "nothing left behind");
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task ACrashInTheMiddleOfARaid_CarriesOn_AndStillUnlocks()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            await chat.SendAsync(admin, "/raid");
            Assert.IsTrue(Locked(chat));

            await chat.CrashAndRestartAsync();
            Assert.IsNotNull(RaidGuard.IncidentIn(chat.ChatId), "the raid is still on after the restart");
            var late = chat.Add("Late", MemberState.Left);
            chat.Deliver(chat.Join(late));
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(MemberState.Restricted, chat.Telegram.GetMember(chat.ChatId, late.Id), "still quarantining");

            await chat.AdvanceAsync(TimeSpan.FromMinutes(11));
            Assert.IsFalse(Locked(chat), "unlocked with the permissions saved before the crash");
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task RegularsAllPostingTheSameSticker_IsNoRaid()
        {
            await using var chat = await HarnessChat.StartAsync();
            RaidGuard.SetMode(chat.ChatId, RaidMode.Auto);
            var regulars = Regulars(chat, 15);

            foreach (var r in regulars) chat.Deliver(chat.Photo(r, uniqueId: "party-sticker"));
            await chat.AdvanceAsync(TimeSpan.FromMinutes(1));

            Assert.IsNull(RaidGuard.IncidentIn(chat.ChatId));
            Assert.IsFalse(Locked(chat));
            Assert.IsTrue(regulars.All(r => chat.Telegram.GetMember(chat.ChatId, r.Id) == MemberState.Member));
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task ANewMembersBareLink_IsReported_AndBannedOnlyWhenAnAdminSaysSo()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var regular = Regulars(chat, 1)[0];
            var newcomer = chat.Add("Newcomer", MemberState.Left);
            await chat.JoinAsync(newcomer);

            await chat.SendAsync(regular, "https://example.com/news");
            var link = await chat.SendAsync(newcomer, "https://t.me/+cheapfollowers");

            var report = chat.Telegram.SentMessages.Single(m => m.Text?.Contains("posted nothing but a link") == true);
            StringAssert.Contains(report.Text, "Newcomer");
            Assert.AreEqual(1, chat.Telegram.MessagesFrom(chat.ChatId, newcomer.Id).Count, "nothing deleted before an admin decides");

            await chat.PressAsync(admin, report, $"raidlink:{chat.ChatId}:ban");

            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, newcomer.Id));
            Assert.AreEqual(0, chat.Telegram.MessagesFrom(chat.ChatId, newcomer.Id).Count, "the link went with them");
            Assert.AreEqual(1, chat.Telegram.MessagesFrom(chat.ChatId, regular.Id).Count, "a regular's link is left alone");
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task ALongStandingMember_WhoLeftAndRejoined_IsNotNew_AndAGameBotsLinkIsNotABareLink()
        {
            // #28: a member with a long history rejoined; their next link, and a newcomer's game invite through the
            // game's inline bot, were reported as "new here and posted nothing but a link".
            await using var chat = await HarnessChat.StartAsync();
            chat.Add("Admin", MemberState.Administrator);
            var veteran = chat.Add("Veteran", MemberState.Left);
            chat.Hashes[$"{chat.ChatId}:users:{veteran.Id}", "msgs"] = "30000"; // no "first": from before it was kept
            var talker = chat.Add("Talker", MemberState.Left);
            chat.Hashes[$"{chat.ChatId}:users:{talker.Id}", "msgs"] = "25"; // past 20, far from 10x
            var newcomer = chat.Add("Newcomer", MemberState.Left);
            await chat.JoinAsync(veteran);
            await chat.JoinAsync(talker);
            await chat.JoinAsync(newcomer);

            Assert.IsNull(chat.Hashes[$"{chat.ChatId}:users:{veteran.Id}", "joined"], "a rejoin keeps their history");
            Assert.IsNotNull(chat.Hashes[$"{chat.ChatId}:users:{newcomer.Id}", "joined"]);
            Assert.AreEqual(Helpers.TrustLevel.Established, await Helpers.MemberTrust.OfAsync(chat.ChatId, veteran.Id));
            Assert.AreEqual(Helpers.TrustLevel.Established, await Helpers.MemberTrust.OfAsync(chat.ChatId, talker.Id),
                "joined is not rewritten for someone who talked here");

            await chat.SendAsync(veteran, "https://example.com/news");
            var invite = chat.Text(newcomer, "https://t.me/werewolfbot?startgroup=game");
            invite.ViaBot = new Telegram.Bot.Types.User { Id = 7_000_003, IsBot = true, FirstName = "Werewolf", Username = "werewolfbot" };
            await chat.PostAsync(invite);
            Assert.IsFalse(chat.Telegram.SentMessages.Any(m => m.Text?.Contains("posted nothing but a link") == true));

            await chat.SendAsync(newcomer, "https://t.me/+cheapfollowers");
            Assert.AreEqual(1, chat.Telegram.SentMessages.Count(m => m.Text?.Contains("posted nothing but a link") == true),
                "the newcomer's own link still is");
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task ANewMembersLinkToAMessageInTheGroup_IsNotABareLink()
        {
            // #32: players point at what someone said with a link to the message; that was reported as a bare link.
            await using var chat = await HarnessChat.StartAsync();
            chat.Add("Admin", MemberState.Administrator);
            var newcomer = chat.Add("Newcomer", MemberState.Left);
            await chat.JoinAsync(newcomer);
            var internalId = chat.ChatId.ToString()[4..];

            await chat.SendAsync(newcomer, $"https://t.me/c/{internalId}/42");
            await chat.SendAsync(newcomer, $"t.me/c/{internalId}/43");
            Assert.IsFalse(chat.Telegram.SentMessages.Any(m => m.Text?.Contains("posted nothing but a link") == true));

            await chat.SendAsync(newcomer, $"https://t.me/c/{internalId}/44 https://t.me/+cheapfollowers");
            Assert.AreEqual(1, chat.Telegram.SentMessages.Count(m => m.Text?.Contains("posted nothing but a link") == true),
                "an outside link beside it still is");
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task SlashRaid_LocksAtOnce_AndSlashRaidOff_PutsThePermissionsBack()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = Regulars(chat, 1)[0];
            var custom = new Telegram.Bot.Types.ChatPermissions { CanSendMessages = true, CanSendPhotos = false, CanInviteUsers = false };
            chat.Telegram.SetChatPermissions(chat.ChatId, custom);

            await chat.SendAsync(member, "/raid");
            Assert.IsNull(RaidGuard.IncidentIn(chat.ChatId), "admins only");

            await chat.SendAsync(admin, "/raid");
            Assert.IsTrue(Locked(chat));
            StringAssert.Contains(chat.Replies.Last(r => r.Contains("Raid mode is on")), $"tg://user?id={admin.Id}");

            await chat.SendAsync(admin, "/raid off");
            var restored = chat.Telegram.ChatPermissions(chat.ChatId);
            Assert.AreEqual((true, false, false), (restored.CanSendMessages, restored.CanSendPhotos, restored.CanInviteUsers),
                "exactly the group's own permissions");
            Assert.IsTrue(chat.Replies.Any(r => r.Contains("Raid mode is over")));
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task ARaidThatKeepsComing_KeepsRaidModeOn()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Add("Admin", MemberState.Administrator);
            RaidGuard.SetMode(chat.ChatId, RaidMode.Auto);

            for (var wave = 0; wave < 4; wave++)
            {
                await RaidAsync(chat, 16, TimeSpan.FromSeconds(1), picture: $"wave{wave}", prefix: $"W{wave}R");
                await chat.AdvanceAsync(TimeSpan.FromMinutes(6));
                Assert.IsTrue(Locked(chat), $"still on after wave {wave}");
            }
            await chat.AdvanceAsync(TimeSpan.FromMinutes(11));
            Assert.IsFalse(Locked(chat), "over once it stopped");
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task TwoRaidedGroups_DoNotSlowACalmOne()
        {
            await using var raided = await HarnessChat.StartAsync(chatId: -1001000000001, title: "Raided one");
            var other = raided.Group(-1001000000002, "Raided two");
            var calm = raided.Group(-1001000000003, "Calm");
            RaidGuard.SetMode(raided.ChatId, RaidMode.Auto);
            RaidGuard.SetMode(other.ChatId, RaidMode.Auto);
            var calmAdmin = calm.Add("CalmAdmin", MemberState.Administrator);
            var troll = calm.Add("Troll");

            var first = RaidAsync(raided, 30, TimeSpan.FromMilliseconds(200));
            await first;
            await RaidAsync(other, 30, TimeSpan.FromMilliseconds(200));
            var asked = calm.Clock.UtcNow;
            await calm.SendAsync(calmAdmin, $"/ban {troll.Id}");

            var ban = calm.Telegram.Accepted.First(c => c.Method == "banChatMember" && c.ChatId == calm.ChatId);
            Assert.IsTrue(ban.At - asked <= TimeSpan.FromSeconds(2), $"the calm group waited {(ban.At - asked).TotalSeconds}s");
            AssertOnly429s(raided);
        }

        [TestMethod]
        public async Task LosingTheRightsMidRaid_TellsTheGroupOnce_AndCarriesOnWhenTheyAreBack()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            RaidGuard.SetMode(chat.ChatId, RaidMode.Auto);
            chat.Telegram.SetBotCanRestrict(chat.ChatId, false);

            var raiders = await RaidAsync(chat, 20, TimeSpan.FromSeconds(1));
            var callsWithoutRights = chat.Telegram.Calls.Count(c => FakeTelegram.IsModeration(c.Method));
            Assert.IsTrue(callsWithoutRights <= 6, $"{callsWithoutRights} moderation calls while the bot had no rights");

            chat.Telegram.SetBotCanRestrict(chat.ChatId, true);
            await chat.AdvanceAsync(TimeSpan.FromMinutes(3));

            Assert.IsTrue(Locked(chat));
            Assert.IsTrue(raiders.All(r => chat.Telegram.GetMember(chat.ChatId, r.Id) is MemberState.Kicked or MemberState.Restricted));
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task ModeOff_DetectsNothing_ButSlashRaidStillWorks()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            await chat.SendAsync(admin, "/raidmode off");
            Assert.IsTrue(chat.Replies.Last().Contains("off"));

            await RaidAsync(chat, 20, TimeSpan.FromSeconds(1));
            Assert.IsNull(RaidGuard.IncidentIn(chat.ChatId));
            Assert.IsFalse(chat.Replies.Any(r => r.Contains("Possible raid")));

            await chat.SendAsync(admin, "/raid");
            Assert.IsTrue(Locked(chat));
            AssertOnly429s(chat);
        }

        [TestMethod]
        public async Task JoinsSeenOnlyAsMemberUpdates_AreEnough()
        {
            await using var chat = await HarnessChat.StartAsync();
            chat.Add("Admin", MemberState.Administrator);
            RaidGuard.SetMode(chat.ChatId, RaidMode.Auto);

            var raiders = await RaidAsync(chat, 20, TimeSpan.FromSeconds(1), viaLink: true);

            Assert.IsTrue(Locked(chat));
            Assert.IsTrue(raiders.All(r => chat.Telegram.GetMember(chat.ChatId, r.Id) is MemberState.Kicked or MemberState.Restricted));
            AssertOnly429s(chat);
        }
    }
}
