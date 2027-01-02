using System.Collections.Generic;
using System.Linq;

namespace Enforcer5.Detection
{
    /// <summary>When a sign can be known: on the message itself, or after a lookup.</summary>
    internal enum SignPhase
    {
        /// <summary>From the message and in-memory caches, in the message handler.</summary>
        Inline,

        /// <summary>After a lookup (profile, mention, model), best effort.</summary>
        Enriched
    }

    /// <summary>
    /// What a sign, and a decision about a member, is about (build step 7c, Daniel 2026-10-28): rules that hold
    /// everywhere (spam, ads, scams, raids, impersonation) or the group's own rules (its language, media and
    /// length limits, flood, a game's rules). A member can be trusted to post safely without being trusted to
    /// keep a group's rules, so only <see cref="Abuse"/> says anything about trust.
    /// </summary>
    internal static class SignCategory
    {
        internal const string Abuse = "abuse";
        internal const string GroupRule = "group";
    }

    /// <summary>A sign the engine knows, with what a group gets unless it sets its own (design section 3).</summary>
    /// <param name="Name">Stored in <c>detections.sign</c> and as <c>sign:{name}</c> in <c>detection_policies</c>.</param>
    /// <param name="NewcomersOnly">Only counts for members who are not established, approved or admins.</param>
    /// <param name="LiveFromDayOne">Acts during the group's observe weeks too (edit rules, the ported checks).</param>
    /// <param name="Ported">
    /// One of the checks that existed before the engine (design section 1). The check keeps its own
    /// settings, exemptions, action and notices, and tells the engine what it did
    /// (<see cref="DetectionEngine.Checked"/>), which records it. Build step 4 moved them behind the
    /// engine with no change in what they do; step 18 gives them the shared actions.
    /// </param>
    /// <param name="Category"><see cref="SignCategory"/>: abuse, or one of the group's own rules.</param>
    internal sealed record SignDefinition(string Name, SignPhase Phase, SignPolicy Default, bool NewcomersOnly,
        bool LiveFromDayOne = false, bool Ported = false, string Category = SignCategory.Abuse);

    /// <summary>
    /// Every sign there is. A check may only report a sign listed here, so that
    /// <c>detections</c> has one name per thing and a group's settings can name it. The signs of later
    /// steps are listed already with their default from the design; nothing reports them yet.
    /// </summary>
    internal static class SignCatalog
    {
        private static readonly Dictionary<string, SignDefinition> Signs = new();

        private static SignDefinition Add(string name, SignPhase phase, int weight, string action, bool newcomersOnly = true,
            bool delete = false, bool report = false, bool liveFromDayOne = false, bool ported = false)
        {
            var sign = new SignDefinition(name, phase, new SignPolicy(true, action, weight, delete, report), newcomersOnly,
                liveFromDayOne, ported);
            Signs[name] = sign;
            return sign;
        }

        // Newcomer signs (design section 3).
        internal static readonly SignDefinition LinkOutside = Add("link_outside", SignPhase.Inline, 2, "score");
        internal static readonly SignDefinition MentionOutside = Add("mention_outside", SignPhase.Enriched, 2, "score");
        internal static readonly SignDefinition ForwardChannel = Add("forward_channel", SignPhase.Inline, 1, "score");
        internal static readonly SignDefinition FirstPostMedia = Add("first_post_media", SignPhase.Inline, 1, "score");
        internal static readonly SignDefinition PostedSoon = Add("posted_soon", SignPhase.Inline, 1, "score");
        internal static readonly SignDefinition SameAsNewcomers = Add("same_as_newcomers", SignPhase.Inline, 2, "score");
        internal static readonly SignDefinition NameImpersonation = Add("name_impersonation", SignPhase.Inline, 4, "report", report: true);
        internal static readonly SignDefinition NameKeyword = Add("name_keyword", SignPhase.Inline, 2, "score");
        internal static readonly SignDefinition BioLink = Add("bio_link", SignPhase.Enriched, 1, "score");
        internal static readonly SignDefinition BioMention = Add("bio_mention", SignPhase.Enriched, 1, "score");
        internal static readonly SignDefinition PersonalChannel = Add("personal_channel", SignPhase.Enriched, 1, "score");
        internal static readonly SignDefinition ChannelReputation = Add("channel_reputation", SignPhase.Enriched, 3, "score");
        // A file an admin banned (step 12): for everyone but admins and approved members, live from day one.
        internal static readonly SignDefinition BannedMedia = Add("banned_media", SignPhase.Inline, 3, "delete", newcomersOnly: false,
            delete: true, liveFromDayOne: true);
        // A live match reports on its own, whatever the score; nothing is deleted (Daniel, 2026-12-09).
        internal static readonly SignDefinition SimilarToBanned = Add("similar_to_banned", SignPhase.Enriched, 2, "report", report: true);

        /// <summary>
        /// The signs about what a message says, not about who posted it or when: a removal decided on a report (with no message
        /// of its own) makes the messages these were about references for <see cref="Detection.SimilarToBanned"/>. Timing,
        /// profile and name signs are left out, so a raider's "hi all" never becomes one (Daniel, 2026-12-09). So are the
        /// signs that only say a message is like another (<c>same_as_newcomers</c>, also two greetings; <c>similar_to_banned</c>,
        /// whose mistakes would become references themselves) and the edit signs (Daniel, 2027-01-02).
        /// </summary>
        internal static readonly string[] AboutTheText =
        {
            "link_outside", "mention_outside", "forward_channel", "raid_link", "filter:invite_link", "filter:phone", "filter:crypto"
        };
        internal static readonly SignDefinition JoinedDuringRaid = Add("joined_during_raid", SignPhase.Inline, 1, "score");

        // Bots brought in by a member who is not an admin (BotGuard): for everyone but admins and approved members,
        // live from day one. A guest bot summoned: its answer is removed by BotGuard, the summoning post deleted here.
        internal static readonly SignDefinition SummonedBot = Add("summoned_bot", SignPhase.Inline, 3, "report", newcomersOnly: false,
            delete: true, report: true, liveFromDayOne: true);
        internal static readonly SignDefinition AddedBot = Add("added_bot", SignPhase.Inline, 3, "report", newcomersOnly: false,
            report: true, liveFromDayOne: true);

        // Edit rules (section 4): for everyone but admins and approved members, live from day one.
        // Swaps (Daniel, 2026-11-30; EditCheck.Decide): what happens depends on the scan, who and where; Delete here means
        // "delete clean swaps in older posts" (off by default), Report "tell the admins about them".
        internal static readonly SignDefinition EditSwap = Add("edit_swap", SignPhase.Inline, 3, "report", newcomersOnly: false,
            report: true, liveFromDayOne: true);
        // A member reported an edit the bot flagged: deleted for safety (the group's choice, on by default) and the admins'
        // report updated. Nobody was around to see a risky edit to a recent post in the 10 minutes after it: the admins
        // are asked to look (EditWatch).
        internal static readonly SignDefinition EditReported = Add("edit_reported", SignPhase.Enriched, 2, "report", newcomersOnly: false,
            delete: true, report: true, liveFromDayOne: true);
        internal static readonly SignDefinition EditUnseen = Add("edit_unseen", SignPhase.Enriched, 1, "report", newcomersOnly: false,
            report: true, liveFromDayOne: true);
        // Late edits: report and delete for newcomers; established members only scored (Daniel, 2026-11-26: their reports were
        // nearly all marked false); each group can change it.
        internal static readonly SignDefinition EditLate = Register(Add("edit_late", SignPhase.Inline, 1, "report", newcomersOnly: false,
            report: true, liveFromDayOne: true) with
        {
            Default = new SignPolicy(true, "report", 1, Report: true, DeleteNewcomers: true, QuietEstablished: true)
        });

        // NSFW images (Daniel, 2026-11-05; NsfwSigns): off until a group turns them on in its Detection menu, then live at once.
        // An image or sticker anyone but an admin or approved member posts: deleted and reported.
        internal static readonly SignDefinition ImageNsfw = Register(Add("image_nsfw", SignPhase.Enriched, 3, "delete", newcomersOnly: false,
            delete: true, report: true, liveFromDayOne: true) with { Default = new SignPolicy(false, "delete", 3, Delete: true, Report: true) });
        // A new member's profile photos or personal channel: muted and reported (the action is the group's choice).
        internal static readonly SignDefinition ProfileNsfw = Register(Add("profile_nsfw", SignPhase.Enriched, 3, "mute",
            report: true, liveFromDayOne: true) with { Default = new SignPolicy(false, "mute", 3, Report: true) });

        // The checks that existed before the engine (build step 4). Each applies to whom it always has and
        // does what its own settings say; the engine records it. They add nothing to the score (weight 0),
        // so a member's score still means what the newcomer signs saw.
        private static SignDefinition Ported(string name, string category = SignCategory.GroupRule) =>
            Add(name, SignPhase.Inline, 0, "none", newcomersOnly: false, liveFromDayOne: true, ported: true) with { Category = category };

        // The group's own limits (flood too: chatty games flood), and raids and mass adds, which are abuse.
        internal static readonly SignDefinition Flood = Register(Ported("flood"));
        internal static readonly SignDefinition MediaLock = Register(Ported("media_lock"));
        internal static readonly SignDefinition TextLength = Register(Ported("text_length"));
        internal static readonly SignDefinition NameLength = Register(Ported("name_length"));
        internal static readonly SignDefinition InlineBot = Register(Ported("inline_bot"));
        internal static readonly SignDefinition StickerSet = Register(Ported("sticker_set"));
        internal static readonly SignDefinition EmojiSet = Register(Ported("emoji_set"));
        internal static readonly SignDefinition ChannelPost = Register(Ported("channel_post"));
        internal static readonly SignDefinition RaidLink = Register(Ported("raid_link", SignCategory.Abuse));
        internal static readonly SignDefinition MassAdd = Register(Ported("mass_add", SignCategory.Abuse));

        private static SignDefinition Register(SignDefinition sign) => Signs[sign.Name] = sign;

        /// <summary>
        /// A filter (design section 5): <c>filter:{preset}</c> or <c>filter:{id}</c> of an admin's rule. Like
        /// the ported checks, a filter acts itself and the engine records it.
        /// </summary>
        internal const string FilterPrefix = "filter:";

        private static readonly SignDefinition Filter =
            new SignDefinition(FilterPrefix, SignPhase.Inline, new SignPolicy(true, "none", 0), false, true, true);

        /// <summary>The sign, or null when there is no such sign.</summary>
        internal static SignDefinition Get(string name)
        {
            if (name == null) return null;
            if (Signs.TryGetValue(name, out var sign)) return sign;
            return name.StartsWith(FilterPrefix, System.StringComparison.Ordinal) && name.Length > FilterPrefix.Length
                ? Filter with { Name = name }
                : null;
        }

        internal static IReadOnlyCollection<SignDefinition> All => Signs.Values;

        /// <summary>Adds a sign for a test; replaced when one with the same name is added again.</summary>
        internal static SignDefinition AddForTests(string name, int weight, string action, bool newcomersOnly = true,
            bool delete = false, bool report = false, bool liveFromDayOne = false, string category = SignCategory.Abuse) =>
            Register(Add(name, SignPhase.Inline, weight, action, newcomersOnly, delete, report, liveFromDayOne) with { Category = category });

        /// <summary>
        /// What <paramref name="sign"/> is about in a group with <paramref name="filters"/>: a filter by its preset,
        /// or by what the admins marked their own rule; any other sign by the catalog.
        /// </summary>
        internal static string CategoryOf(string sign, FilterSettings filters)
        {
            if (sign != null && sign.StartsWith(FilterPrefix, System.StringComparison.Ordinal))
            {
                var rule = sign.Substring(FilterPrefix.Length);
                if (FilterPresets.Get(rule) is { } preset) return preset.Category;
                return long.TryParse(rule, out var id) && filters?.OwnRules.FirstOrDefault(r => r.Id == id) is { } own
                    ? own.Category
                    : SignCategory.GroupRule;
            }
            return Get(sign)?.Category ?? SignCategory.Abuse;
        }
    }
}
