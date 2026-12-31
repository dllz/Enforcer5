using System.Linq;
using System.Threading.Tasks;
using Dapper;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Tests.Harness
{
    /// <summary>
    /// Reports (PostgreSQL rollout step 6) driven end to end: a member reports a message, the admin
    /// acts from the buttons in their private chat with the bot, then solves it. Needs the test
    /// database.
    /// </summary>
    [TestClass]
    [TestCategory("Harness")]
    [DoNotParallelize] // the harness takes over Bot.Api, Redis.db and PostgresStorage
    public class ReportScenarios
    {
        private sealed class Report
        {
            public long Id { get; set; }
            public long? ReporterTelegramId { get; set; }
            public string ReporterDisplay { get; set; }
            public long? TargetTelegramId { get; set; }
            public long ReportMessageId { get; set; }
            public long? TargetMessageId { get; set; }
            public string Status { get; set; }
            public string ResolutionAction { get; set; }
            public long? SolverTelegramId { get; set; }
        }

        private sealed class Action
        {
            public string Name { get; set; }
            public long? ActorTelegramId { get; set; }
        }

        private static async Task<Report[]> Reports(HarnessChat chat)
        {
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<Report>(@"
SELECT r.report_id AS Id, reporter.telegram_user_id AS ReporterTelegramId, r.reporter_display AS ReporterDisplay,
       target.telegram_user_id AS TargetTelegramId, r.report_message_id AS ReportMessageId,
       r.target_message_id AS TargetMessageId, r.status AS Status, r.resolution_action AS ResolutionAction,
       solver.telegram_user_id AS SolverTelegramId
FROM reports r
LEFT JOIN telegram_accounts reporter ON reporter.account_id = r.reporter_account_id
LEFT JOIN telegram_accounts target ON target.account_id = r.target_account_id
LEFT JOIN user_identity_links sl ON sl.user_id = r.solver_user_id AND sl.unlinked_at IS NULL
LEFT JOIN telegram_accounts solver ON solver.account_id = sl.account_id
ORDER BY r.report_id")).ToArray();
        }

        private static async Task<Action[]> Actions(HarnessChat chat, long reportId)
        {
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<Action>(@"
SELECT ra.action AS Name, actor.telegram_user_id AS ActorTelegramId
FROM report_actions ra
LEFT JOIN user_identity_links l ON l.user_id = ra.actor_user_id AND l.unlinked_at IS NULL
LEFT JOIN telegram_accounts actor ON actor.account_id = l.account_id
WHERE ra.report_id = @reportId
ORDER BY ra.report_action_id", new { reportId })).ToArray();
        }

        private static async Task<long?[]> Linked(HarnessChat chat, string table)
        {
            await using var connection = await chat.Database.OpenConnectionAsync();
            return (await connection.QueryAsync<long?>($"SELECT report_id FROM {table} ORDER BY 1")).ToArray();
        }

        // A private group with no link set: the report menu has no go-to-chat button.
        private static Task<HarnessChat> StartAsync() => HarnessChat.StartAsync();

        private static void AssertNoErrors(HarnessChat chat) =>
            Assert.AreEqual(0, chat.Errors.Count, "Errors reported:\n" + string.Join("\n", chat.Errors));

        [TestMethod]
        public async Task Report_DeleteWarnKick_ThenSolve()
        {
            await using var chat = await StartAsync();
            chat.Hashes[$"chat:{chat.ChatId}:warnsettings", "max"] = "3";
            var admin = chat.Add("Admin", MemberState.Administrator, username: "theadmin");
            var reporter = chat.Add("Reporter");
            var spammer = chat.Add("Spammer");
            var spam = await chat.SendAsync(spammer, "buy now");

            var reportMessage = await chat.SendAsync(reporter, "/report", replyTo: spam);

            var report = (await Reports(chat)).Single();
            Assert.AreEqual(((long?)reporter.Id, "Reporter", (long?)spammer.Id, (long)reportMessage.MessageId, (long?)spam.MessageId, "open"),
                (report.ReporterTelegramId, report.ReporterDisplay, report.TargetTelegramId, report.ReportMessageId,
                    report.TargetMessageId, report.Status));

            var dm = chat.Telegram.LastMessageTo(admin.Id);
            await chat.PressAsync(admin, dm, "delflag:");
            await chat.PressAsync(admin, dm, "warnflag:");
            await chat.PressAsync(admin, dm, "kickflag:");
            Assert.AreEqual("open", (await Reports(chat)).Single().Status, "Acting on a report does not solve it.");

            await chat.PressAsync(admin, dm, "solveflag:");

            report = (await Reports(chat)).Single();
            Assert.AreEqual(("resolved", "solved", (long?)admin.Id), (report.Status, report.ResolutionAction, report.SolverTelegramId));
            var actions = await Actions(chat, report.Id);
            CollectionAssert.AreEqual(new[] { "deleted", "warned", "kicked" }, actions.Select(a => a.Name).ToArray());
            Assert.IsTrue(actions.All(a => a.ActorTelegramId == admin.Id));
            CollectionAssert.AreEqual(new long?[] { report.Id }, await Linked(chat, "warning_events"));
            CollectionAssert.AreEqual(new long?[] { report.Id }, await Linked(chat, "sanctions"));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ReportBan_IsLogged_AndSolvedWithTheCommand()
        {
            await using var chat = await StartAsync();
            // With a link set (/setlink), the report menu also has a go-to-chat button.
            chat.Hashes[$"chat:{chat.ChatId}links", "link"] = "https://t.me/+harness";
            var admin = chat.Add("Admin", MemberState.Administrator);
            var reporter = chat.Add("Reporter");
            var spammer = chat.Add("Spammer");
            var spam = await chat.SendAsync(spammer, "buy now");
            var reportMessage = await chat.SendAsync(reporter, "@admin spam", replyTo: spam);

            var dm = chat.Telegram.LastMessageTo(admin.Id);
            Assert.IsTrue(dm.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Any(b => b.Url == "https://t.me/+harness" || b.Url?.StartsWith("https://t.me/") == true));
            // Colours (2026-12-23): only Ban and Solved stand out.
            var styles = dm.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Where(b => b.CallbackData != null)
                .ToDictionary(b => b.CallbackData.Split(':')[0], b => b.Style);
            Assert.AreEqual(KeyboardButtonStyle.Danger, styles["banflag"]);
            Assert.IsNull(styles["kickflag"]);
            Assert.IsNull(styles["delflag"]);
            Assert.AreEqual(KeyboardButtonStyle.Success, styles["solveflag"]);
            Assert.IsNull(styles["warnflag"]);
            await chat.PressAsync(admin, dm, "banflag:");
            await chat.SendAsync(admin, $"/solved {reportMessage.MessageId}");

            var report = (await Reports(chat)).Single();
            Assert.AreEqual(("resolved", (long?)admin.Id), (report.Status, report.SolverTelegramId));
            CollectionAssert.AreEqual(new[] { "banned" }, (await Actions(chat, report.Id)).Select(a => a.Name).ToArray());
            Assert.AreEqual(MemberState.Kicked, chat.Telegram.GetMember(chat.ChatId, spammer.Id));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ReportWithoutAReply_HasNoTarget()
        {
            await using var chat = await StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var reporter = chat.Add("Reporter");

            await chat.SendAsync(reporter, "/report something is off");

            var report = (await Reports(chat)).Single();
            Assert.AreEqual(((long?)reporter.Id, (long?)null, (long?)null, "open"),
                (report.ReporterTelegramId, report.TargetTelegramId, report.TargetMessageId, report.Status));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task ButtonFromBeforeTheHistory_FindsTheOpenReportAgainstTheMember()
        {
            // Buttons already in admins' chats carry no report id.
            await using var chat = await StartAsync();
            var admin = chat.Add("Admin", MemberState.Administrator);
            var reporter = chat.Add("Reporter");
            var spammer = chat.Add("Spammer");
            var spam = await chat.SendAsync(spammer, "buy now");
            await chat.SendAsync(reporter, "/report", replyTo: spam);

            await chat.PressDataAsync(admin, chat.Telegram.LastMessageTo(admin.Id), $"kickflag:{chat.ChatId}:{spammer.Id}");

            var report = (await Reports(chat)).Single();
            CollectionAssert.AreEqual(new[] { "kicked" }, (await Actions(chat, report.Id)).Select(a => a.Name).ToArray());
            CollectionAssert.AreEqual(new long?[] { report.Id }, await Linked(chat, "sanctions"));
            AssertNoErrors(chat);
        }

        [TestMethod]
        public async Task TheSameMessageReportedTwice_IsOneReport()
        {
            await using var chat = await StartAsync();
            chat.Add("Admin", MemberState.Administrator);
            var first = chat.Add("First");
            var second = chat.Add("Second");
            var spammer = chat.Add("Spammer");
            var spam = await chat.SendAsync(spammer, "buy now");

            await chat.SendAsync(first, "/report", replyTo: spam);
            await chat.SendAsync(second, "/report", replyTo: spam);

            Assert.AreEqual(1, (await Reports(chat)).Length);
            AssertNoErrors(chat);
        }

        // ------------------------------------------------------------------ the copies' status (Helpers/ReportStatus)

        private sealed record Case(HarnessChat Chat, HarnessUser Anna, HarnessUser Ben, HarnessUser Reporter, HarnessUser Tom,
            Telegram.Bot.Types.Message Spam, Telegram.Bot.Types.Message Report) : System.IAsyncDisposable
        {
            public ValueTask DisposeAsync() => Chat.DisposeAsync();
            internal Telegram.Bot.Types.Message CopyOf(HarnessUser admin) =>
                Chat.Telegram.SentMessages.First(m => m.Chat.Id == admin.Id && m.ReplyMarkup?.InlineKeyboard.Any() == true || m.Chat.Id == admin.Id && m.Text.Contains("#r"));
            internal int Edits => Chat.Telegram.Accepted.Count(c => c.Method == "editMessageText" && c.ChatId > 0);
            internal void Says(string text)
            {
                foreach (var admin in new[] { Anna, Ben }) StringAssert.Contains(CopyOf(admin).Text, text);
            }
        }

        private static async Task<Case> ReportedAsync()
        {
            var chat = await StartAsync();
            var anna = chat.Add("Anna", MemberState.Administrator);
            var ben = chat.Add("Ben", MemberState.Administrator);
            var reporter = chat.Add("Reporter");
            var tom = chat.Add("Tom");
            var spam = await chat.SendAsync(tom, "look at my site");
            var report = await chat.SendAsync(reporter, "/report", replyTo: spam);
            return new Case(chat, anna, ben, reporter, tom, spam, report);
        }

        private static string[] Urls(Telegram.Bot.Types.Message message) =>
            message.ReplyMarkup.InlineKeyboard.SelectMany(r => r).Where(b => b.Url != null).Select(b => b.Url).ToArray();

        [TestMethod]
        public async Task Status_NobodyThenTaken_IsShownToEveryAdmin()
        {
            await using var c = await ReportedAsync();
            c.Says("Nobody is on this yet");

            await c.Chat.PressAsync(c.Anna, c.CopyOf(c.Anna), "takeflag:");

            c.Says("is on it");
            StringAssert.Contains(c.CopyOf(c.Ben).Text, "Anna");
            Assert.IsTrue(c.CopyOf(c.Ben).ReplyMarkup.InlineKeyboard.SelectMany(r => r).Any(b => b.CallbackData?.StartsWith("banflag:") == true),
                "The buttons stay.");
            await c.Chat.PressAsync(c.Ben, c.CopyOf(c.Ben), "takeflag:");
            Assert.IsTrue(c.CopyOf(c.Anna).Text.Contains("Ben") && !c.CopyOf(c.Anna).Text.Contains("Nobody"), "Another admin can step in.");
            AssertNoErrors(c.Chat);
        }

        [TestMethod]
        public async Task Status_QuestionAndReply_AreShown_AndTheAskerIsTold()
        {
            await using var c = await ReportedAsync();
            var question = await c.Chat.SendAsync(c.Anna, "Why did you post <that>?", replyTo: c.Spam);

            c.Says("no reply yet");
            c.Says("Why did you post &lt;that&gt;?");
            CollectionAssert.Contains(Urls(c.CopyOf(c.Ben)), $"https://t.me/c/1234567890/{question.MessageId}");

            var before = c.Chat.Telegram.SentMessages.Count(m => m.Chat.Id == c.Ben.Id);
            var answer = await c.Chat.SendAsync(c.Tom, "Sorry, wrong chat", replyTo: question);

            c.Says("replied to");
            c.Says("Sorry, wrong chat");
            CollectionAssert.Contains(Urls(c.CopyOf(c.Ben)), $"https://t.me/c/1234567890/{answer.MessageId}");
            var told = c.Chat.Telegram.LastMessageTo(c.Anna.Id);
            StringAssert.Contains(told.Text, "replied to you about report");
            Assert.AreEqual(c.CopyOf(c.Anna).MessageId, told.ReplyToMessage.MessageId);
            Assert.AreEqual(before, c.Chat.Telegram.SentMessages.Count(m => m.Chat.Id == c.Ben.Id), "Only the admin who asked is told.");

            var sent = c.Chat.Telegram.SentMessages.Count;
            await c.Chat.SendAsync(c.Tom, "really", replyTo: question);
            Assert.AreEqual(sent, c.Chat.Telegram.SentMessages.Count, "Once per question.");
            AssertNoErrors(c.Chat);
        }

        [TestMethod]
        public async Task Status_TheChain_FollowsRepliesToReplies()
        {
            await using var c = await ReportedAsync();
            var confirmation = c.Chat.Telegram.LastMessageTo(c.Chat.ChatId);
            var first = await c.Chat.SendAsync(c.Anna, "What is wrong with it?", replyTo: confirmation);
            StringAssert.Contains(c.CopyOf(c.Ben).Text, "Reporter");
            var second = await c.Chat.SendAsync(c.Reporter, "it is an ad", replyTo: first);
            var third = await c.Chat.SendAsync(c.Ben, "I agree", replyTo: second);

            c.Says("is on it");
            CollectionAssert.Contains(Urls(c.CopyOf(c.Anna)), $"https://t.me/c/1234567890/{third.MessageId}");

            // Members talking under the reported message is not about the report.
            await c.Chat.SendAsync(c.Reporter, "nice site", replyTo: c.Spam);
            CollectionAssert.Contains(Urls(c.CopyOf(c.Anna)), $"https://t.me/c/1234567890/{third.MessageId}");
            AssertNoErrors(c.Chat);
        }

        [TestMethod]
        public async Task Status_APostWithoutReplying_MayBeTheAnswer_ForTenMinutes()
        {
            await using var c = await ReportedAsync();
            await c.Chat.SendAsync(c.Anna, "Why?", replyTo: c.Spam);
            await c.Chat.SendAsync(c.Reporter, "hello all");
            c.Says("no reply yet");
            var post = await c.Chat.SendAsync(c.Tom, "it was a mistake");
            c.Says("may be the answer");
            CollectionAssert.Contains(Urls(c.CopyOf(c.Anna)), $"https://t.me/c/1234567890/{post.MessageId}");

            await c.Chat.SendAsync(c.Anna, "And the second one?", replyTo: c.Spam);
            await c.Chat.AdvanceAsync(System.TimeSpan.FromMinutes(11));
            await c.Chat.SendAsync(c.Tom, "good evening");
            c.Says("no reply yet");
            AssertNoErrors(c.Chat);
        }

        [TestMethod]
        public async Task Status_ActionsByButtonAndCommand_ThenSolved_KeepsTheLatestLink()
        {
            await using var c = await ReportedAsync();
            var note = await c.Chat.SendAsync(c.Anna, "please stop", replyTo: c.Spam);
            await c.Chat.PressAsync(c.Anna, c.CopyOf(c.Anna), "delflag:");
            c.Says("Message deleted by");
            await c.Chat.SendAsync(c.Ben, "/ban", replyTo: c.Spam);
            c.Says("Banned by");
            StringAssert.Contains(c.CopyOf(c.Anna).Text, "Ben");

            await c.Chat.PressAsync(c.Ben, c.CopyOf(c.Ben), "solveflag:");
            c.Says("This has been solved by");
            CollectionAssert.AreEqual(new[] { $"https://t.me/c/1234567890/{note.MessageId}" }, Urls(c.CopyOf(c.Anna)));
            AssertNoErrors(c.Chat);
        }

        [TestMethod]
        public async Task Status_ManyReplies_AreOneEdit_AndSolvedIsNeverPutBack()
        {
            await using var c = await ReportedAsync();
            await c.Chat.PressAsync(c.Anna, c.CopyOf(c.Anna), "takeflag:");
            var before = c.Edits;
            for (var i = 0; i < 8; i++) c.Chat.Deliver(c.Chat.Text(c.Anna, $"note {i}", c.Spam));
            await c.Chat.CompleteAsync();
            Assert.AreEqual(before + 2, c.Edits, "One edit for each of the two admins.");

            c.Chat.Deliver(c.Chat.Text(c.Anna, "one more", c.Spam));
            await c.Chat.SettleAsync(flush: false);
            c.Chat.DeliverPress(c.Ben, c.CopyOf(c.Ben), $"solveflag:{c.Chat.ChatId}:{c.Report.MessageId}");
            await c.Chat.CompleteAsync();
            await c.Chat.AdvanceAsync(System.TimeSpan.FromMinutes(2));
            c.Says("This has been solved by");
            Assert.AreEqual(0, c.Chat.Telegram.LimitRefusals.Count);
            AssertNoErrors(c.Chat);
        }

        [TestMethod]
        public async Task Status_A429_IsTriedAgain_AndABlockedAdminIsLeftOut()
        {
            await using var c = await ReportedAsync();
            c.Chat.Telegram.SetNotStarted(c.Ben.Id);
            c.Chat.Telegram.StartMessageStorm(System.TimeSpan.FromSeconds(15), retryAfter: 20);
            await c.Chat.PressAsync(c.Anna, c.CopyOf(c.Anna), "takeflag:");
            await c.Chat.AdvanceAsync(System.TimeSpan.FromMinutes(2));

            StringAssert.Contains(c.CopyOf(c.Anna).Text, "is on it");
            StringAssert.Contains(c.CopyOf(c.Ben).Text, "Nobody is on this yet");
            AssertNoErrors(c.Chat);
        }

        [TestMethod]
        public async Task Status_SurvivesARestart_AndEndsAfterTwoDays()
        {
            await using var c = await ReportedAsync();
            var question = await c.Chat.SendAsync(c.Anna, "Why?", replyTo: c.Spam);
            Enforcer5.Helpers.ReportStatus.ResetForTests();
            await c.Chat.CrashAndRestartAsync();
            await c.Chat.SendAsync(c.Tom, "Sorry", replyTo: question);
            c.Says("replied to");

            await c.Chat.AdvanceAsync(System.TimeSpan.FromHours(49));
            var edits = c.Edits;
            await c.Chat.SendAsync(c.Anna, "ok", replyTo: question);
            Assert.AreEqual(edits, c.Edits);
            // Still solvable, by the copies kept with the report.
            await c.Chat.SendAsync(c.Anna, $"/solved {c.Report.MessageId}");
            c.Says("This has been solved by");
            AssertNoErrors(c.Chat);
        }
    }
}
