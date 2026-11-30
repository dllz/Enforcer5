using System;
using System.Linq;
using Enforcer5.Detection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Enforcer5.Tests.Detection
{
    /// <summary>Detection step 8: what an edit is, from the record of the post and the times.</summary>
    [TestClass]
    public class EditCheckTests
    {
        private static readonly DateTime Posted = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Since = Posted.AddDays(-1);

        [TestMethod]
        public void SwapsAndLateEdits()
        {
            var swap = EditCheck.Judge("photo:a", "sticker:b", Posted, Posted.AddMinutes(1), Since, "t", "t");
            Assert.AreEqual(("edit_swap", "photo", "sticker"), (swap.Sign, swap.From, swap.To));
            Assert.AreEqual("edit_swap", EditCheck.Judge("photo:a", "photo:b", Posted, Posted.AddMinutes(1), Since, "t", "t").Sign, "another photo");
            Assert.AreEqual(("text", "video"), (EditCheck.Judge(null, "video:v", Posted, Posted.AddMinutes(1), Since, "t", "t").From,
                EditCheck.Judge(null, "video:v", Posted, Posted.AddMinutes(1), Since, "t", "t").To));
            Assert.AreEqual("edit_swap", EditCheck.Judge("photo:a", "sticker:b", Posted, Posted.AddDays(2), Since, null, "t").Sign,
                "a swap needs no text record");
            Assert.IsNull(EditCheck.Judge("photo:a", "photo:a", Posted, Posted.AddMinutes(9), Since, "t", "u"), "a caption fixed in time");
            Assert.IsNull(EditCheck.Judge(null, null, Posted, Posted.AddMinutes(9), Since, "t", "u"), "text fixed in time");
            Assert.AreEqual("edit_late", EditCheck.Judge("photo:a", "photo:a", Posted, Posted.AddMinutes(11), Since, "t", "u").Sign);
            Assert.AreEqual("edit_late", EditCheck.Judge(null, null, Posted, Posted.AddHours(40), Since, "t", "u").Sign);
            Assert.IsNull(EditCheck.Judge(null, "photo:x", Since.AddHours(-1), Since.AddMinutes(-55), Since, null, "t"), "before recording, in time");
        }

        [TestMethod]
        public void ALateEdit_NeedsAChangeWeCanSee()
        {
            Assert.IsNull(EditCheck.Judge(null, null, Posted, Posted.AddHours(7), Since, "t", "t"),
                "nothing changed: Telegram re-sends a member's posts when their tag is set");
            Assert.IsNull(EditCheck.Judge("photo:a", "photo:a", Posted, Posted.AddHours(7), Since, "t", "t"), "the same photo and caption");
            Assert.IsNull(EditCheck.Judge(null, null, Posted, Posted.AddMinutes(11), null, null, "t"), "not recorded: can't tell");
            Assert.IsNull(EditCheck.Judge(null, "photo:x", Posted, Posted.AddDays(40), Since, null, "t"), "past the record window");
        }

        [TestMethod]
        public void TheTextHash_SeesTextCaptionsAndHiddenLinks_NotFormatting()
        {
            var plain = new Message { Text = "hello there" };
            var bold = new Message { Text = "hello there", Entities = new[] { new MessageEntity { Type = MessageEntityType.Bold, Offset = 0, Length = 5 } } };
            var link = new Message { Text = "hello there", Entities = new[] { new MessageEntity { Type = MessageEntityType.TextLink, Offset = 0, Length = 5, Url = "https://a.example" } } };
            var other = new Message { Text = "hello there", Entities = new[] { new MessageEntity { Type = MessageEntityType.TextLink, Offset = 0, Length = 5, Url = "https://b.example" } } };
            var caption = new Message { Caption = "hello there" };

            Assert.AreEqual(EditCheck.TextHash(plain), EditCheck.TextHash(bold));
            Assert.AreEqual(EditCheck.TextHash(plain), EditCheck.TextHash(caption));
            Assert.AreNotEqual(EditCheck.TextHash(plain), EditCheck.TextHash(link));
            Assert.AreNotEqual(EditCheck.TextHash(link), EditCheck.TextHash(other), "a link swapped under the same words");
            Assert.AreNotEqual(EditCheck.TextHash(plain), EditCheck.TextHash(new Message { Text = "hello there!" }));
            Assert.AreEqual(EditCheck.TextHash(new Message()), EditCheck.TextHash(new Message { Caption = "" }), "no text at all");
        }

        // ------------------------------------------------------------------ Decide (Daniel, 2026-11-30)

        private static readonly EditFinding Swap = new("edit_swap", "photo", "photo", TimeSpan.FromMinutes(1));
        private static readonly EditFinding Late = new("edit_late", null, null, TimeSpan.FromHours(1));
        private static readonly SignPolicy SwapPolicy = SignCatalog.EditSwap.Default;
        private static readonly SignPolicy LatePolicy = SignCatalog.EditLate.Default;

        private static EditDecision D(EditFinding f, bool newcomer, int? since, EditScan scan = EditScan.None, bool link = false,
            SignPolicy swap = null) => EditCheck.Decide(f, new EditContext(newcomer, since, scan, link), swap ?? SwapPolicy, LatePolicy);

        [TestMethod]
        public void Decide_Swaps()
        {
            Assert.AreEqual(new EditDecision(true, true, false, "nsfw"), D(Swap, false, 0, EditScan.Flagged));
            Assert.AreEqual(new EditDecision(true, true, false, "unscanned"), D(Swap, false, 0, EditScan.Unknown));
            Assert.AreEqual(new EditDecision(true, true, false, "newcomer"), D(Swap, true, 0, EditScan.Clean));
            Assert.AreEqual(new EditDecision(false, false, true, "recent"), D(Swap, false, 14, EditScan.Clean));
            Assert.AreEqual(new EditDecision(false, true, false, "buried"), D(Swap, false, 15, EditScan.Clean));
            Assert.AreEqual(new EditDecision(false, true, false, "buried"), D(Swap, false, null, EditScan.Clean), "from before what is kept");
            Assert.AreEqual(new EditDecision(true, true, false, "buried"), D(Swap, false, 40, EditScan.Clean, swap: SwapPolicy with { Delete = true }));
            Assert.AreEqual(new EditDecision(false, false, false, "recent"), D(Swap, false, 2, EditScan.Clean, swap: SwapPolicy with { Report = false }),
                "a group that only scores swaps is not asked about them");
        }

        [TestMethod]
        public void Decide_LateEdits()
        {
            Assert.AreEqual(new EditDecision(false, false, false, "plain"), D(Late, true, 40));
            Assert.AreEqual(new EditDecision(false, false, false, "plain"), D(Late, false, 40));
            Assert.AreEqual(new EditDecision(true, true, false, "newcomer"), D(Late, true, 2, link: true));
            Assert.AreEqual(new EditDecision(false, true, false, "buried"), D(Late, false, 40, link: true));
            Assert.AreEqual(new EditDecision(false, false, true, "recent"), D(Late, false, 3, link: true));
            Assert.IsTrue(EditCheck.Decide(Late, new EditContext(false, 40, EditScan.None, false), SwapPolicy,
                LatePolicy with { QuietEstablished = false }).Report, "a group that reports regulars' rewording");
        }

        [TestMethod]
        public void Targets_AreLinksAndMentions_AndAnEditAddingOneIsSeen()
        {
            var before = new Message { Text = "see https://Example.com/ and @Someone", Entities = new[]
            {
                new MessageEntity { Type = MessageEntityType.Url, Offset = 4, Length = 20 },
                new MessageEntity { Type = MessageEntityType.Mention, Offset = 29, Length = 8 }
            } };
            var same = new Message { Text = "look example.com @someone", Entities = new[]
            {
                new MessageEntity { Type = MessageEntityType.Url, Offset = 5, Length = 11 },
                new MessageEntity { Type = MessageEntityType.Mention, Offset = 17, Length = 8 }
            } };
            var hidden = new Message { Text = "click here", Entities = new[] { new MessageEntity { Type = MessageEntityType.TextLink, Offset = 0, Length = 5, Url = "https://bad.example" } } };
            Assert.AreEqual(2, EditCheck.Targets(before).Count);
            Assert.IsFalse(EditCheck.AddsTarget(EditCheck.Targets(before), EditCheck.Targets(same)), "scheme, case and a trailing slash aside");
            Assert.IsTrue(EditCheck.AddsTarget(EditCheck.Targets(before), EditCheck.Targets(hidden)));
            Assert.IsFalse(EditCheck.AddsTarget(null, EditCheck.Targets(hidden)), "a record from before targets were kept");

            var (hash, targets) = EditCheck.ParseRecord(EditCheck.TextRecord(hidden));
            Assert.AreEqual(EditCheck.TextHash(hidden), hash);
            CollectionAssert.AreEqual(EditCheck.Targets(hidden).ToList(), targets.ToList());
            Assert.AreEqual(("abc", (System.Collections.Generic.IReadOnlyList<string>)null), EditCheck.ParseRecord("abc"));
        }
    }
}
