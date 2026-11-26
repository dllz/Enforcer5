using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Detection;
using Enforcer5.Helpers;
using Enforcer5.Raids;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// False report takes back what the bot did on its own (Daniel, 2026-11-26): its ban, mute and warns, as the admin who
    /// pressed it, and says so on the report; an admin's own decision stands. A raid's Ignore takes back raid mode's.
    /// Needs the test database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [TestCategory("Detection")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class FalseReportUndoScenarios
    {
        private static readonly SignDefinition Bans = SignCatalog.AddForTests("test_undo_ban", 1, "ban", report: true);
        private static readonly SignDefinition Mutes = SignCatalog.AddForTests("test_undo_mute", 1, "mute", report: true);
        private static readonly SignDefinition Warns = SignCatalog.AddForTests("test_undo_warn", 1, "warn", report: true);
        private static readonly SignDefinition Deletes = SignCatalog.AddForTests("test_undo_delete", 1, "delete", delete: true, report: true);

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        private static Message Report(HarnessChat chat, HarnessUser admin) =>
            chat.Telegram.SentMessages.Single(m => m.Chat.Id == admin.Id && m.Text?.StartsWith("🛡") == true);

        private static string LastEdit(HarnessChat chat, HarnessUser admin) =>
            chat.Telegram.Accepted.Last(c => c.Method == "editMessageText" && c.ChatId == admin.Id).Text;

        private static Task GoLive(HarnessChat chat) =>
            chat.ChangeSettingsAsync(p => p with { Engine = p.Engine with { ObserveUntil = chat.Clock.GetUtcNow().AddMinutes(-1) } });

        private static async Task PressFine(HarnessChat chat, HarnessUser admin)
        {
            var report = Report(chat, admin);
            var data = report.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Single(b => b.CallbackData?.EndsWith(":fine") == true).CallbackData;
            await chat.PressDataAsync(admin, report, data);
            await chat.SettleAsync();
        }

        private static async Task<(HarnessUser Admin, HarnessUser Member, Message Message)> Flagged(HarnessChat chat, SignDefinition sign)
        {
            await GoLive(chat);
            var admin = chat.Add("Admin", MemberState.Administrator);
            var member = chat.Add("Member");
            var message = await chat.SendAsync(member, "hello");
            await DetectionEngine.HitAsync(chat.ChatId, member.Id, message, new SignHit(sign.Name));
            await chat.SettleAsync();
            await HistoryWriter.FlushAsync();
            return (admin, member, message);
        }

        private static async Task<string[]> Labels(HarnessChat chat, long userId)
        {
            await HistoryWriter.FlushAsync();
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<string>(@"
SELECT l.label || ':' || l.action || ':' || l.source || CASE WHEN l.undone_at IS NULL THEN '' ELSE ':undone' END
FROM member_labels l JOIN telegram_accounts a ON a.account_id = l.account_id
WHERE a.telegram_user_id = @UserId ORDER BY l.label_id", new { UserId = userId })).ToArray();
        }

        [TestMethod]
        public async Task FalseReport_LiftsTheBotsBan_LabelsTheUndo_AndTheReportSaysSo()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, member, _) = await Flagged(chat, Bans);
            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, member.Id));

            await PressFine(chat, admin);

            Assert.AreEqual(MemberState.Left, chat.Telegram.GetMember(chat.ChatId, member.Id), "unbanned: they can join again");
            var labels = await Labels(chat, member.Id);
            CollectionAssert.Contains(labels, "bad:ban:auto:undone");
            CollectionAssert.Contains(labels, "fine:fine:report");
            CollectionAssert.Contains(labels, "undo:unban:report");
            StringAssert.Contains(LastEdit(chat, admin), "Undone: unbanned");
            await using var connection = await chat.Database.OpenConnectionAsync();
            Assert.AreEqual("fine", await connection.ExecuteScalarAsync<string>("SELECT outcome FROM detections WHERE sign = @Sign",
                new { Sign = Bans.Name }), "learning sees the sign's detection as a false one");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task FalseReport_LiftsTheBotsMute()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, member, _) = await Flagged(chat, Mutes);
            Assert.AreEqual(MemberState.Restricted, chat.Telegram.GetMember(chat.ChatId, member.Id));

            await PressFine(chat, admin);

            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, member.Id));
            CollectionAssert.Contains(await Labels(chat, member.Id), "undo:unmute:report");
            StringAssert.Contains(LastEdit(chat, admin), "Undone: unmuted");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task FalseReport_TakesTheBotsWarnOff()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, member, _) = await Flagged(chat, Warns);
            Assert.AreEqual(1, chat.WarnCount(member));

            await PressFine(chat, admin);

            Assert.AreEqual(0, chat.WarnCount(member));
            StringAssert.Contains(LastEdit(chat, admin), "warns taken off: 1");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task FalseReport_LeavesAnAdminsOwnBanStanding()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, member, message) = await Flagged(chat, Mutes);
            await chat.SendAsync(admin, "/ban", message);
            await chat.SettleAsync();
            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, member.Id));

            await PressFine(chat, admin);

            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, member.Id), "the admin's decision stands");
            StringAssert.Contains(LastEdit(chat, admin), "an admin's own ban or mute stands");
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task FalseReport_OnADeletedPost_SaysItCannotComeBack_AndChangesNothingElse()
        {
            await using var chat = await HarnessChat.StartAsync();
            var (admin, member, _) = await Flagged(chat, Deletes);

            await PressFine(chat, admin);

            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, member.Id));
            StringAssert.Contains(LastEdit(chat, admin), "deleted messages cannot be brought back");
            Assert.IsFalse((await Labels(chat, member.Id)).Any(l => l.StartsWith("undo:")));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public void Plan_UndoesTheBan_NotTheMuteUnderIt_AndNothingRestrictiveAfterAnAdmin()
        {
            Assert.AreEqual(new FalseReportUndo.Summary(true, false, 2, false, false),
                FalseReportUndo.Plan(new[] { "mute", "warn", "warn", "ban" }, adminActed: false));
            Assert.AreEqual(new FalseReportUndo.Summary(false, true, 0, false, false), FalseReportUndo.Plan(new[] { "tempmute" }, false));
            Assert.AreEqual(new FalseReportUndo.Summary(false, false, 1, false, true), FalseReportUndo.Plan(new[] { "ban", "warn" }, true));
            Assert.IsFalse(FalseReportUndo.Plan(Array.Empty<string>(), true).Any);
            Assert.AreEqual(new FalseReportUndo.Summary(false, false, 0, true, false), FalseReportUndo.Plan(new[] { "kick" }, false));
        }

        [TestMethod]
        public async Task IgnoringARaidAlert_LiftsWhatRaidModeDidToItsSuspects_NotWhatOtherChecksDid()
        {
            await using var chat = await HarnessChat.StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var raiders = Enumerable.Range(0, 16).Select(i => chat.Add($"Raider{i}", MemberState.Left)).ToList();
            foreach (var r in raiders)
            {
                chat.Deliver(chat.MemberJoined(r, "https://t.me/+leaked", "old link"));
                await chat.AdvanceAsync(TimeSpan.FromSeconds(1));
                chat.Deliver(chat.Photo(r, uniqueId: "scam-picture", caption: "free crypto t.me/scam"));
            }
            await chat.AdvanceAsync(TimeSpan.FromSeconds(10));
            var alert = chat.Telegram.SentMessages.Last(m => m.Text?.Contains("Possible raid") == true);
            var suspects = RaidGuard.IncidentIn(chat.ChatId).Suspects.ToList();
            Assert.IsTrue(suspects.Count > 0);
            // As raid mode muting a suspect would have: its own decision, labelled raid.
            var muted = suspects[0];
            await Enforcer5.Actions.ActionSeam.SubmitAsync(new Enforcer5.Actions.ActionRequest
            {
                Kind = Enforcer5.Actions.ActionKind.TempMute, ChatId = chat.ChatId, TargetId = muted,
                Source = Enforcer5.Actions.ActionSource.Raid, Reason = RaidGuard.SuspectReason, UntilUtc = chat.Clock.GetUtcNow().UtcDateTime.AddHours(1)
            });
            // And flood control's, which the admin did not judge by ignoring the raid.
            var flooded = suspects[1];
            await Enforcer5.Actions.ActionSeam.SubmitAsync(new Enforcer5.Actions.ActionRequest
            {
                Kind = Enforcer5.Actions.ActionKind.TempMute, ChatId = chat.ChatId, TargetId = flooded,
                Source = Enforcer5.Actions.ActionSource.Flood, Reason = "Flood", UntilUtc = chat.Clock.GetUtcNow().UtcDateTime.AddHours(1)
            });
            await chat.SettleAsync();
            await HistoryWriter.FlushAsync();
            Assert.AreEqual(MemberState.Restricted, chat.Telegram.GetMember(chat.ChatId, muted));
            Assert.AreEqual(MemberState.Restricted, chat.Telegram.GetMember(chat.ChatId, flooded));

            await chat.PressAsync(admin, alert, $"raid:{chat.ChatId}:ignore");
            await chat.SettleAsync();

            Assert.AreEqual(MemberState.Member, chat.Telegram.GetMember(chat.ChatId, muted));
            Assert.AreEqual(MemberState.Restricted, chat.Telegram.GetMember(chat.ChatId, flooded), "not raid mode's");
            var labels = await Labels(chat, muted);
            CollectionAssert.Contains(labels, "bad:tempmute:auto:undone");
            CollectionAssert.Contains(labels, "undo:unmute:raid");
            Assert.AreEqual(0, chat.Errors.Count(e => !e.Contains("Too Many Requests")), string.Join("\n", chat.Errors));
        }
    }
}
