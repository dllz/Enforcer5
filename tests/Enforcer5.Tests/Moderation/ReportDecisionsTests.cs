using System;
using Enforcer5.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;

namespace Enforcer5.Tests.Moderation
{
    [TestClass]
    public class ReportDecisionsTests
    {
        private const long Bot = 1;
        private static readonly User Member = new() { Id = 3 };

        private static Message Report(string text = "/report spam", Message about = null) => new() { Id = 20, Text = text, ReplyToMessage = about };
        private static Message About(string text = null, string caption = null) => new() { Id = 10, From = Member, Text = text, Caption = caption };

        [TestMethod]
        public void WhichReportsAreTaken()
        {
            static bool NotAsked() => throw new InvalidOperationException();
            Assert.AreEqual(ReportIntake.Send, ReportDecisions.Intake(Member, false, () => false, Bot));
            Assert.AreEqual(ReportIntake.Drop, ReportDecisions.Intake(Member, false, () => true, Bot));
            Assert.AreEqual(ReportIntake.AlreadyReported, ReportDecisions.Intake(Member, true, NotAsked, Bot));
            Assert.AreEqual(ReportIntake.Drop, ReportDecisions.Intake(new User { Id = Bot, IsBot = true }, false, NotAsked, Bot));
            Assert.AreEqual(ReportIntake.Send, ReportDecisions.Intake(new User { Id = 9, IsBot = true }, false, NotAsked, Bot), "another bot, admin or not");
        }

        [TestMethod]
        public void WhichReportSolvedIsAbout()
        {
            Assert.AreEqual(SolvedTarget.Report, ReportDecisions.Solved(Report(about: About()), "77", out var id));
            Assert.AreEqual(10, id, "the reply goes before the number");
            Assert.AreEqual(SolvedTarget.Report, ReportDecisions.Solved(Report(), "77", out id));
            Assert.AreEqual(77, id);
            Assert.AreEqual(SolvedTarget.Unreadable, ReportDecisions.Solved(Report(), "abc", out _));
            Assert.AreEqual(SolvedTarget.Nothing, ReportDecisions.Solved(Report(), null, out _));
        }

        [TestMethod]
        public void WhatAnAdminsCopyShows()
        {
            Assert.AreEqual(new AdminCopy(true, true, 10), ReportDecisions.Copy(Report(about: About("buy")), forwarded: true));
            Assert.AreEqual(new AdminCopy(false, true, 20), ReportDecisions.Copy(Report(about: About("buy")), forwarded: false), "no buttons about a message not shown");
            Assert.AreEqual(new AdminCopy(false, false, 20), ReportDecisions.Copy(Report(), forwarded: true), "the forward is the report itself");
            Assert.AreEqual(new AdminCopy(false, true, 20), ReportDecisions.Copy(Report(), forwarded: false));
            Assert.AreEqual(new AdminCopy(false, false, 20), ReportDecisions.Copy(Report(text: null), forwarded: false));
        }

        [TestMethod]
        public void TheReportedText_IsSentWhereItCouldNotBeForwarded()
        {
            Assert.IsNull(ReportDecisions.TextInstead(Report(about: About("buy")), forwarded: true));
            Assert.AreEqual("buy", ReportDecisions.TextInstead(Report(about: About("buy")), forwarded: false));
            Assert.AreEqual("a photo", ReportDecisions.TextInstead(Report(about: About(caption: "a photo")), forwarded: false));
            Assert.IsNull(ReportDecisions.TextInstead(Report(about: About()), forwarded: false));
            Assert.IsNull(ReportDecisions.TextInstead(Report(), forwarded: false));
        }

        [TestMethod]
        public void ALongReport_IsCut()
        {
            Assert.AreEqual("short", ReportDecisions.Quoted("short"));
            Assert.IsNull(ReportDecisions.Quoted(null));
            Assert.AreEqual(ReportDecisions.MaxText + 1, ReportDecisions.Quoted(new string('x', 5000)).Length);
        }

        [TestMethod]
        public void WhichLinkACopyGets()
        {
            Assert.AreEqual(ReportLink.ToMessage, ReportDecisions.Link("group", "https://t.me/+abc"));
            Assert.AreEqual(ReportLink.ToChat, ReportDecisions.Link(null, "https://t.me/+abc"));
            Assert.AreEqual(ReportLink.None, ReportDecisions.Link(null, "No"));
            Assert.AreEqual(ReportLink.None, ReportDecisions.Link("", null));
        }
    }
}
