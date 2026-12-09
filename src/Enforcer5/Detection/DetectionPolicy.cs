using System;
using System.Collections.Generic;
using System.Linq;
using Enforcer5.Helpers;
using Enforcer5.Models;

namespace Enforcer5.Detection
{
    /// <summary>
    /// Everything the automatic checks need to know about one group's settings, as one immutable
    /// value (Detection v2, step 2; docs/detection-design.md section 2). PostgreSQL holds it
    /// (<c>group_settings</c>, <c>detection_policies</c>, <c>group_filters</c>);
    /// <see cref="DetectionSettings"/> keeps it in memory and caches it in Redis.
    /// <para>
    /// The values mean what the checks do with them, not what the old Redis hashes said: flood is
    /// <see cref="FloodSettings.Enabled"/> where the hash had <c>Flood = "no"</c>, actions are
    /// lowercase, and a value a check treats as "not set" stays null so the check keeps behaving as
    /// it did (a missing flood limit turns flood off; a missing media or length action takes no
    /// action). Only <see cref="LegacySettings"/> knows the old encodings.
    /// </para>
    /// </summary>
    internal sealed record DetectionPolicy(
        long Version,
        FloodSettings Flood,
        MediaSettings Media,
        bool MuteOnJoin,
        FilterSettings Filters,
        LengthSettings TextLength,
        LengthSettings NameLength,
        WarnSettings Warns,
        int TempbanMinutes,
        int TempmuteMinutes,
        IReadOnlyList<InlineBotBlock> InlineBots,
        IReadOnlyList<string> StickerSets,
        ChannelPostSettings ChannelPosts,
        EngineSettings Engine,
        IReadOnlyList<EmojiSetEntry> EmojiSets)
    {
        /// <summary>Whether custom emoji from the pack <paramref name="setName"/> (lowercase) are deleted here.</summary>
        internal bool EmojiSetBlocked(string setName) =>
            setName != null && EmojiSets.Any(e => e.Blocks && e.Name == setName);

        /// <summary>The admins found the pack fine after Detection banned it as NSFW: it is not banned again here.</summary>
        internal bool EmojiSetAllowed(string setName) =>
            setName != null && EmojiSets.Any(e => e.Kind == EmojiSetEntry.Allowed && e.Name == setName);

        /// <summary>The actions an automatic check can take (design section 1).</summary>
        internal static readonly string[] Actions =
            { "none", "score", "report", "delete", "warn", "mute", "tempmute", "kick", "tempban", "ban" };

        /// <summary>A group nothing was ever stored for: what the checks did with empty hashes.</summary>
        internal static DetectionPolicy Empty { get; } = new DetectionPolicy(
            Version: 0,
            Flood: new FloodSettings(true, null, null, new Dictionary<string, bool>()),
            Media: new MediaSettings(new Dictionary<string, bool>(), null, null),
            MuteOnJoin: false,
            Filters: FilterSettings.Empty,
            TextLength: new LengthSettings(false, null, null, null),
            NameLength: new LengthSettings(false, null, null, null),
            Warns: new WarnSettings(Methods.DefaultMaxWarns, WarnSettings.Kick),
            TempbanMinutes: Duration.DefaultMinutes,
            TempmuteMinutes: Duration.DefaultMinutes,
            InlineBots: Array.Empty<InlineBotBlock>(),
            StickerSets: Array.Empty<string>(),
            ChannelPosts: new ChannelPostSettings(false, Array.Empty<AllowedChannel>()),
            Engine: EngineSettings.Default,
            EmojiSets: Array.Empty<EmojiSetEntry>());

        /// <summary>
        /// What <c>Service.GenerateSettings</c> gives a new group (or one reset with /menu): it sets
        /// these and leaves everything else as it was, as it did on the old hashes.
        /// </summary>
        internal DetectionPolicy WithNewGroupDefaults()
        {
            var counted = new Dictionary<string, bool>(Flood.Counted);
            foreach (var type in new[] { "image", "video", "sticker", "gif" }) counted[type] = true;
            var blocked = new Dictionary<string, bool>(Media.Blocked);
            foreach (var type in MediaSettings.MenuTypes) blocked[type] = false;
            return this with
            {
                Flood = new FloodSettings(false, 5, "kick", counted),
                Media = new MediaSettings(blocked, "tempban", 3),
                Filters = Filters.WithPreset(FilterPresets.Arabic, null).WithPreset(FilterPresets.Rtl, null),
                TextLength = new LengthSettings(true, OnMessage.DefaultMaxTextLength, OnMessage.DefaultMaxTextLines, "kick"),
                NameLength = new LengthSettings(true, OnMessage.DefaultMaxNameLength, null, "kick"),
                Warns = new WarnSettings(Methods.DefaultMaxWarns, WarnSettings.Ban)
            };
        }

        /// <summary>Same settings, ignoring <see cref="Version"/>.</summary>
        internal bool SameSettingsAs(DetectionPolicy other) =>
            other != null && DetectionPolicyJson.Serialize(Canonical(this)) == DetectionPolicyJson.Serialize(Canonical(other));

        /// <summary>Version 0 and the maps in key order (PostgreSQL's jsonb does not keep the order).</summary>
        private static DetectionPolicy Canonical(DetectionPolicy policy) => policy with
        {
            Version = 0,
            EmojiSets = policy.EmojiSets.OrderBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.Kind, StringComparer.Ordinal).ToList(),
            Flood = policy.Flood with { Counted = new SortedDictionary<string, bool>(policy.Flood.Counted.ToDictionary(e => e.Key, e => e.Value), StringComparer.Ordinal) },
            Media = policy.Media with { Blocked = new SortedDictionary<string, bool>(policy.Media.Blocked.ToDictionary(e => e.Key, e => e.Value), StringComparer.Ordinal) },
            Engine = policy.Engine with { Signs = new SortedDictionary<string, SignPolicy>(policy.Engine.Signs.ToDictionary(e => e.Key, e => e.Value), StringComparer.Ordinal) },
            // Ids are the database's; a rule is the same rule by what it is.
            Filters = policy.Filters with
            {
                Rules = policy.Filters.Rules
                    .Where(r => r.Enabled || r.Kind != FilterRule.PresetKind) // a preset that is off is no preset
                    .Select(r => r with { Id = 0 })
                    .OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Preset, StringComparer.Ordinal)
                    .ThenBy(r => r.Target, StringComparer.Ordinal).ThenBy(r => r.Pattern, StringComparer.Ordinal)
                    .ToList()
            }
        };
    }

    /// <summary>
    /// A custom emoji pack on a group's list (Daniel, 2026-11-09; PostgreSQL <c>group_filters</c>, target <c>emoji_set</c>):
    /// banned by an admin (<see cref="Admin"/>, /block), banned by Detection as NSFW (<see cref="Auto"/>), or found fine by
    /// the admins after that (<see cref="Allowed"/>), so Detection does not ban it here again.
    /// </summary>
    /// <param name="Name">The pack's name, lowercase.</param>
    internal sealed record EmojiSetEntry(string Name, string Kind)
    {
        internal const string Admin = "exact";
        internal const string Auto = "auto";
        internal const string Allowed = "allowed";

        internal bool Blocks => Kind is Admin or Auto;
    }

    /// <param name="Enabled">Flood checking is on (the old <c>Flood = "no"</c>).</param>
    /// <param name="MaxMessages">Messages allowed per window; null turns flood off, as a missing or unreadable <c>MaxFlood</c> did.</param>
    /// <param name="Action">kick, warn, tempban or ban; null or anything else takes no action.</param>
    /// <param name="Counted">Content types the group set: true counts, false is exempt. Unlisted types count.</param>
    internal sealed record FloodSettings(bool Enabled, int? MaxMessages, string Action, IReadOnlyDictionary<string, bool> Counted)
    {
        internal const int DefaultMaxMessages = 5;

        /// <summary>The exception types the flood menu always shows (text is shown on its own).</summary>
        internal static readonly string[] MenuTypes = { "image", "video", "sticker", "gif" };

        internal bool IsExempt(string contentType) =>
            contentType != null && Counted.TryGetValue(contentType, out var counted) && !counted;
    }

    /// <param name="Blocked">Content types the group set (<c>Methods.GetContentType</c> names): true blocked, false allowed.</param>
    /// <param name="Action">kick, tempban or ban once <see cref="WarnLimit"/> is reached; null strikes and deletes only.</param>
    /// <param name="WarnLimit">Strikes before the action; null is <see cref="DefaultWarnLimit"/>.</param>
    internal sealed record MediaSettings(IReadOnlyDictionary<string, bool> Blocked, string Action, int? WarnLimit)
    {
        /// <summary>What the media check used when nothing was stored (new groups get 3).</summary>
        internal const int DefaultWarnLimit = 2;

        /// <summary>The types the media menu always shows, in its order; others show when set.</summary>
        internal static readonly string[] MenuTypes = { "image", "audio", "video", "sticker", "gif", "voice", "contact", "file", "link" };

        internal bool IsBlocked(string contentType) =>
            contentType != null && Blocked.TryGetValue(contentType, out var blocked) && blocked;

        internal int EffectiveWarnLimit => WarnLimit ?? DefaultWarnLimit;
    }

    /// <param name="Enabled">The check is on.</param>
    /// <param name="MaxCharacters">Null is the check's default.</param>
    /// <param name="MaxLines">Text only; null is the check's default.</param>
    /// <param name="Action">kick, warn, tempban or ban; null asks the admins to choose one.</param>
    internal sealed record LengthSettings(bool Enabled, int? MaxCharacters, int? MaxLines, string Action);

    /// <param name="MaxWarns">Warns that trigger <paramref name="Action"/>; always positive.</param>
    /// <param name="Action">kick or ban.</param>
    /// <param name="PrewarnMode">
    /// What a prewarn is (Daniel, 2026-11-06): <see cref="Convert"/>, prewarns turn into warns at the next warn (as
    /// before); <see cref="Half"/>, half a warn: every second prewarn is a warn at once, and a warn leaves them alone.
    /// Missing (a cache entry from before) or unknown is <see cref="Convert"/>.
    /// </param>
    internal sealed record WarnSettings(int MaxWarns, string Action, string PrewarnMode = WarnSettings.Convert)
    {
        internal const string Kick = "kick";
        internal const string Ban = "ban";
        internal const string Convert = "convert";
        internal const string Half = "half";

        /// <summary>Prewarns are half a warn here.</summary>
        internal bool PrewarnIsHalf => PrewarnMode == Half;

        /// <summary>A stored value as a mode: <see cref="Half"/> or else <see cref="Convert"/>.</summary>
        internal static string Mode(string stored) => stored == Half ? Half : Convert;
    }

    /// <param name="Enabled">Posts made as a channel are removed.</param>
    /// <param name="Allowed">Channels that may post anyway.</param>
    internal sealed record ChannelPostSettings(bool Enabled, IReadOnlyList<AllowedChannel> Allowed)
    {
        internal bool IsAllowed(long channelId) => Allowed.Any(c => c.Id == channelId);
    }

    /// <summary>
    /// How the Detection engine treats one group (design sections 1 and 3).
    /// </summary>
    /// <param name="ObserveUntil">
    /// Until then the group is in observe mode: signs are recorded with what would have been done,
    /// nothing is done. Null for a group the engine has not seen yet; it starts then
    /// (<see cref="ObserveFor"/>). An admin going live sets it to now.
    /// </param>
    /// <param name="ReportAt">A member's score at which the admins get one report about them.</param>
    /// <param name="MuteAt">A member's score at which they are muted, when <paramref name="MuteEnabled"/>.</param>
    /// <param name="Signs">The group's own settings for a sign, by name; others use <see cref="SignCatalog"/>.</param>
    /// <param name="RetentionDays">
    /// How long detection data about the group's members is kept with their account (design section 12):
    /// one of <see cref="RetentionChoices"/>. Set in the Detection menu; carried out by the nightly job of
    /// build step 14.
    /// </param>
    /// <param name="ReportTo">
    /// Where the group's reports go (design section 6, build step 7): <see cref="ToAdmins"/> (each admin
    /// who started the bot, in private, unless they opted out), <see cref="ToAdminChat"/> or
    /// <see cref="ToBoth"/>. Without a linked admin chat they go to the admins.
    /// </param>
    /// <param name="AdminChatId">The group's admin chat, linked from the Reports menu; null for none.</param>
    /// <param name="Learn">
    /// Detection adjusts the group's levels from its admins' decisions (build step 7b, <see cref="TrustLearning"/>):
    /// the established level and <paramref name="ReportAt"/>. On by default; the admins see every change.
    /// </param>
    /// <param name="TrustMessages">The established level learned from the admins: messages; null is the usual (nightly) one.</param>
    /// <param name="TrustDays">The same for days.</param>
    /// <param name="TrustChangedAt">When the learned established level last went up; it eases back after a week without.</param>
    /// <param name="LearnedOn">The day (UTC) the nightly learning last ran for the group, so both editions run it once.</param>
    /// <param name="ProposedReportAt">The report level last proposed while watching, so it is not proposed every night.</param>
    /// <param name="NsfwLevel">What the NSFW checks flag (<see cref="Images.NsfwLevels"/>); null is strict.</param>
    internal sealed record EngineSettings(DateTimeOffset? ObserveUntil, int ReportAt, int MuteAt, bool MuteEnabled,
        IReadOnlyDictionary<string, SignPolicy> Signs, int RetentionDays = EngineSettings.DefaultRetentionDays,
        string ReportTo = EngineSettings.ToAdmins, long? AdminChatId = null, bool Learn = true,
        int? TrustMessages = null, int? TrustDays = null, DateTimeOffset? TrustChangedAt = null,
        DateTimeOffset? LearnedOn = null, int? ProposedReportAt = null, string AiText = null, string AiImage = null,
        string NsfwLevel = null)
    {
        internal const int DefaultReportAt = 3;
        internal static readonly TimeSpan ObserveFor = TimeSpan.FromDays(14);
        internal const int DefaultRetentionDays = 365;
        internal static readonly int[] RetentionChoices = { 90, 365, 730 };

        internal const string ToAdmins = "admins";
        internal const string ToAdminChat = "chat";
        internal const string ToBoth = "both";
        internal static readonly string[] ReportChoices = { ToAdmins, ToAdminChat, ToBoth };

        /// <summary>Reports go to the admins in private: chosen, or the admin chat is chosen but none is linked.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        internal bool ReportsToAdmins => ReportTo != ToAdminChat || AdminChatId == null;

        /// <summary>The admin chat reports go to, or null.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        internal long? ReportChat => ReportTo != ToAdmins ? AdminChatId : null;

        internal static EngineSettings Default { get; } =
            new EngineSettings(null, DefaultReportAt, 6, false, new Dictionary<string, SignPolicy>());

        internal bool Observing(DateTimeOffset now) => ObserveUntil == null || now < ObserveUntil;

        /// <summary>
        /// What the group does with texts like ones that got someone removed (build step 15; <see cref="SimilarToBanned"/>):
        /// <see cref="AiModes.Watch"/> unless it chose otherwise (Daniel, 2026-11-05: watching from the start, so data builds up),
        /// <see cref="AiModes.Live"/> once live is allowed (Daniel, 2026-12-09).
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        internal string TextSimilarity => AiModes.Of(AiText);

        /// <summary>The same for images (<see cref="SimilarToBanned"/>).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        internal string ImageSimilarity => AiModes.Of(AiImage);

        /// <summary>What the group does with <paramref name="sign"/>: its own setting, else the catalog's.</summary>
        internal SignPolicy For(string sign) =>
            Signs.TryGetValue(sign, out var own) ? own : SignCatalog.Get(sign)?.Default ?? SignPolicy.Off;
    }

    /// <summary>
    /// What a group does with a model's sign (design section 9): nothing (<see cref="Off"/>: nothing of it is even sent to the
    /// model service), <see cref="Watch"/> (recorded as what it would have done, mode trial, nothing done and the score left
    /// alone) or <see cref="Live"/> (a sign like any other), offered only once the model passed its eval
    /// (<see cref="SimilarToBanned.LiveAllowed"/>).
    /// </summary>
    internal static class AiModes
    {
        internal const string Off = "off";
        internal const string Watch = "watch";
        internal const string Live = "live";
        internal static readonly string[] All = { Off, Watch, Live };

        /// <summary>
        /// The stored mode; when none, <see cref="Live"/> where live is allowed (<c>MlLive</c>; Daniel, 2026-12-09: the pilot's
        /// groups act), else <see cref="Watch"/>.
        /// </summary>
        internal static string Of(string stored) =>
            stored is Off or Watch or Live ? stored : SimilarToBanned.LiveAllowed ? Live : Watch;

        /// <summary>The mode after <paramref name="mode"/> in the menu; live only when allowed.</summary>
        internal static string Next(string mode, bool liveAllowed) => Of(mode) switch
        {
            Off => Watch,
            Watch => liveAllowed ? Live : Off,
            _ => Off
        };
    }

    /// <param name="Enabled">The sign is looked for at all.</param>
    /// <param name="Action">One of <see cref="DetectionPolicy.Actions"/>.</param>
    /// <param name="Weight">What it adds to the member's score.</param>
    /// <param name="Delete">The message goes too, whatever the action.</param>
    /// <param name="Report">The admins are told, whatever the score.</param>
    /// <param name="DeleteNewcomers">The message goes too when the member is new (late edits: build step 8).</param>
    /// <param name="SkipEstablished">Established members are left out of a sign that otherwise applies to everyone.</param>
    /// <param name="QuietEstablished">
    /// Established members are only scored: the sign never reports them by itself (late edits by default: 782 reports in 30
    /// days, 62 marked false and none confirmed; Daniel, 2026-11-26). Their score can still reach the report level.
    /// </param>
    internal sealed record SignPolicy(bool Enabled, string Action, int Weight, bool Delete = false, bool Report = false,
        bool DeleteNewcomers = false, bool SkipEstablished = false, bool QuietEstablished = false)
    {
        internal static SignPolicy Off { get; } = new SignPolicy(false, "none", 0);
    }
}
