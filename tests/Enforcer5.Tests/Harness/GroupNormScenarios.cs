using System;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Enforcer5.Detection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Harness
{
    /// <summary>What is normal in a group (Daniel, 2027-01-02): recorded with each new member's sign, changing nothing yet.</summary>
    [TestClass]
    [TestCategory("Harness")]
    [TestCategory("Detection")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class GroupNormScenarios
    {
        [TestMethod]
        public async Task InAMediaGroup_AFirstPhotoRightAfterJoining_IsRecordedAsCommon_AndStillReported()
        {
            await using var chat = await HarnessChat.StartAsync();
            await chat.ChangeSettingsAsync(p => p with
            {
                Engine = p.Engine with { ObserveUntil = chat.Clock.GetUtcNow().AddMinutes(-1), ReportAt = 2 }
            });
            var admin = chat.Add("Admin", MemberState.Administrator);
            for (var i = 0; i < GroupNorms.MinNormal; i++)
            {
                var member = chat.Add($"Member {(char)('a' + i)}");
                await chat.JoinAsync(member);
                await chat.SendPhotoAsync(member, $"photo{i}");
                await chat.AdvanceAsync(TimeSpan.FromMinutes(20)); // no surge
            }
            await chat.SettleAsync();
            await DetectionRecorder.FlushAsync();
            Assert.AreEqual("few", (await Norm(chat, "first_post_media")).State, "nobody to compare the first with");
            GroupNorms.ResetForTests(); // the next day's count

            var reports = Reports(chat, admin);
            var newcomer = chat.Add("Newcomer");
            await chat.JoinAsync(newcomer);
            await chat.SendPhotoAsync(newcomer, "photo-new");
            await chat.SettleAsync();
            await DetectionRecorder.FlushAsync();

            Assert.AreEqual(reports + 1, Reports(chat, admin), "only recorded: the report comes as before");
            Assert.AreEqual(2, MemberScores.Of(chat.ChatId, newcomer.Id), "and the score is what it was");
            foreach (var sign in new[] { "first_post_media", "posted_soon" })
                Assert.AreEqual(("common", 20, 20, 0, 2), await Norm(chat, sign), sign);
            Assert.AreEqual(0, chat.Errors.Count, string.Join("\n", chat.Errors));
        }

        private static int Reports(HarnessChat chat, HarnessUser admin) =>
            chat.Telegram.SentMessages.Count(m => m.Chat.Id == admin.Id && m.Text?.StartsWith("🛡") == true);

        /// <summary>The newest detection of the sign.</summary>
        private static async Task<(string State, int Normal, int Of, int Score, int ReportAt)> Norm(HarnessChat chat, string sign)
        {
            await using var connection = await chat.Database.OpenConnectionAsync();
            return await connection.QueryFirstAsync<(string, int, int, int, int)>(@"
SELECT n ->> 'state', (n ->> 'normal')::int, (n ->> 'normal_of')::int, (n ->> 'score')::int, (n ->> 'report_at')::int
FROM (SELECT detection_id, evidence -> 'norm' AS n FROM detections WHERE sign = @sign) d ORDER BY detection_id DESC", new { sign });
        }
    }
}
