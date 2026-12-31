using System;
using Enforcer5.Actions;
using Enforcer5.Enforcement;
using Enforcer5.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Moderation
{
    [TestClass]
    public class ModerationCommandTests
    {
        private const long Bot = 1, Admin = 2, Member = 3;
        private static readonly ActionRequest Request = new() { Kind = ActionKind.Warn, ChatId = -1001, TargetId = Member, Source = ActionSource.Command };

        private static Message Command(string text, string repliedText = null, bool reply = false) => new()
        {
            Text = text, From = new User { Id = Admin },
            ReplyToMessage = reply || repliedText != null ? new Message { From = new User { Id = Member }, Text = repliedText } : null
        };

        [TestMethod]
        public void TheReason_IsWhatWasTyped_ElseTheMessageRepliedTo()
        {
            Assert.AreEqual("spam", ModerationCommand.Reason(Command("/ban spam", "buy now"), new[] { "ban", "spam" }));
            Assert.AreEqual("buy now", ModerationCommand.Reason(Command("/ban", "buy now"), new[] { "ban", null }));
            Assert.AreEqual("buy now", ModerationCommand.Reason(Command("/ban ", "buy now"), new[] { "ban", "" }));
            Assert.IsNull(ModerationCommand.Reason(Command("/ban"), new[] { "ban", null }));
            Assert.IsNull(ModerationCommand.Reason(Command("/ban", reply: true), new[] { "ban" }), "a photo has no text");
        }

        [TestMethod]
        public void TheBotAndTheAdminThemselves_ArePassedOver()
        {
            Assert.IsTrue(ModerationCommand.IsPassedOver(Bot, Admin, Bot));
            Assert.IsTrue(ModerationCommand.IsPassedOver(Admin, Admin, Bot));
            Assert.IsFalse(ModerationCommand.IsPassedOver(Member, Admin, Bot));
        }

        [TestMethod]
        public void WhoATempbanNames()
        {
            Assert.AreEqual(new NamedMember(NamedBy.Id, Member), ModerationCommand.TempbanTarget(Command("/tempban 2h", reply: true), "2h"));
            Assert.AreEqual(new NamedMember(NamedBy.Id, 55), ModerationCommand.TempbanTarget(Command("/tempban 55 2h"), " 55 2h"));
            Assert.AreEqual(new NamedMember(NamedBy.Username, Username: "@name"), ModerationCommand.TempbanTarget(Command("/tempban @name 2h"), "@name 2h"));
            Assert.AreEqual(NamedBy.Unreadable, ModerationCommand.TempbanTarget(Command("/tempban name 2h"), "name 2h").By);
            foreach (var nothing in new[] { null, "", "  " })
                Assert.AreEqual(NamedBy.Nobody, ModerationCommand.TempbanTarget(Command("/tempban"), nothing).By);
        }

        [TestMethod]
        public void HowLong_TypedOrTheGroupsOwn()
        {
            static int NotAsked() => throw new InvalidOperationException("the group's length is only for a command without one");
            Assert.AreEqual(TimeSpan.FromHours(2), ModerationCommand.Length(Command("/tempban 2h", reply: true), "2h", NotAsked));
            Assert.AreEqual(TimeSpan.FromMinutes(30), ModerationCommand.Length(Command("/tempban 55 30"), "55 30", NotAsked));
            Assert.AreEqual(TimeSpan.FromMinutes(90), ModerationCommand.Length(Command("/tempban 55"), "55", () => 90));
            Assert.AreEqual(TimeSpan.FromMinutes(90), ModerationCommand.Length(Command("/tempban", reply: true), null, () => 90));
            Assert.IsNull(ModerationCommand.Length(Command("/tempban 2 weeks", reply: true), "2 weeks", NotAsked));
            Assert.IsNull(ModerationCommand.Length(Command("/tempban 400d", reply: true), "400d", NotAsked));
        }

        [TestMethod]
        public void WhatAWarnIsAnswered()
        {
            var done = new ActionResult(Request, EnforcementResult.Done);
            var limit = done with { Escalation = done };
            Assert.AreEqual(WarnAnswer.Warn, ModerationCommand.AnswerTo(done, prewarn: false));
            Assert.AreEqual(WarnAnswer.ReachedLimit, ModerationCommand.AnswerTo(limit, prewarn: false));
            Assert.AreEqual(WarnAnswer.Prewarn, ModerationCommand.AnswerTo(done, prewarn: true));
            Assert.AreEqual(WarnAnswer.PrewarnMadeWarn, ModerationCommand.AnswerTo(done with { BecameWarn = true }, prewarn: true));
            Assert.AreEqual(WarnAnswer.PrewarnReachedLimit, ModerationCommand.AnswerTo(limit with { BecameWarn = true }, prewarn: true));

            var refused = new ActionResult(Request, EnforcementResult.Refuse(Refusal.TargetIsAdmin));
            Assert.AreEqual(WarnAnswer.None, ModerationCommand.AnswerTo(refused, prewarn: false));
            Assert.AreEqual(WarnAnswer.None, ModerationCommand.AnswerTo(refused, prewarn: true));
        }
    }
}
