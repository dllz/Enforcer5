using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using Enforcer5.Data;
using Enforcer5.Helpers;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Enforcer5.Joins
{
    /// <summary>What an invite link does with someone who opens it.</summary>
    internal enum LinkKind
    {
        /// <summary>Nobody joined with it while the bot watched.</summary>
        Unknown,
        Asks,
        Direct,
        Dead
    }

    /// <summary>
    /// Whether a group is set up for the join captcha (Daniel, 2026-12-22): shown on its menu, with a guide. The Bot API
    /// tells nothing about a link another admin made, and its page on t.me says "Join Group" whether or not it asks
    /// (compared on prod, 2026-12-22), so what a link does is known from the joins the bot saw through it; the page only
    /// says whether it still works.
    /// </summary>
    internal static class JoinSetup
    {
        private static readonly TimeSpan LookBack = TimeSpan.FromDays(30);
        private static readonly Regex Invite = new(@"(?:t|telegram)\.(?:me|dog)/(?:\+|joinchat/)([\w-]{8,64})", RegexOptions.IgnoreCase);
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 1 << 20 };

        /// <summary>The t.me page of an invite link's code. Settable for tests.</summary>
        internal static Func<string, Task<string>> Page { get; set; } = DownloadAsync;

        internal static Task<string> DownloadAsync(string code) => Http.GetStringAsync($"https://t.me/+{code}");

        /// <summary>The code of a private invite link in <paramref name="text"/>; null when there is none.</summary>
        internal static string CodeOf(string text) => text != null && Invite.Match(text) is { Success: true } m ? m.Groups[1].Value : null;

        /// <summary>A link that no longer works has a page without the group's name.</summary>
        internal static bool IsDead(string page) => page.Contains("tgme_page", StringComparison.Ordinal) && !page.Contains("tgme_page_title", StringComparison.Ordinal);

        /// <summary>What the link does, from its page and the joins seen through it.</summary>
        internal static async Task<LinkKind> KindAsync(string code, IReadOnlyList<UsedLink> used)
        {
            try
            {
                if (IsDead(await Page(code))) return LinkKind.Dead;
            }
            catch (Exception e)
            {
                // t.me not reachable: the joins still say what it does.
                LogHelper.Info($"Join captcha: no page for an invite link: {e.GetBaseException().Message}");
            }
            var seen = used.FirstOrDefault(u => CodeOf(u.Link) is { } start && code.StartsWith(start, StringComparison.Ordinal));
            return seen == null ? LinkKind.Unknown : seen.Asks ? LinkKind.Asks : LinkKind.Direct;
        }

        internal static async Task<IReadOnlyList<UsedLink>> UsedAsync(long chatId)
        {
            if (!Storage.PostgresStorage.Ready) return Array.Empty<UsedLink>();
            try
            {
                return await Repositories.RaidCapture.UsedLinksAsync(chatId, Clock.UtcNow - LookBack);
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, "Reading the invite links people joined with");
                return Array.Empty<UsedLink>();
            }
        }

        /// <summary>Whether the bot may invite users, without which it gets no join requests; null when Telegram does not say.</summary>
        internal static async Task<bool?> MayInviteAsync(long chatId)
        {
            var admins = await AdminDirectory.GetAsync(chatId);
            if (admins == null) return null;
            return admins.FirstOrDefault(a => a.User.Id == Bot.Me?.Id) is ChatMemberAdministrator { CanInviteUsers: true };
        }

        internal static string Describe(LinkKind kind, XDocument lang) => Methods.GetLocaleString(lang, $"captchaLink_{kind.ToString().ToLowerInvariant()}");

        /// <summary>The state of the group, a line for each thing that matters, as the menu shows it.</summary>
        internal static async Task<string> StatusAsync(long chatId, XDocument lang)
        {
            var lines = new StringBuilder();
            void Line(string text) => lines.Append(lines.Length == 0 ? "" : "\n").Append(text);
            if (await MayInviteAsync(chatId) is { } may) Line(Methods.GetLocaleString(lang, may ? "captchaSetupInvite" : "captchaSetupNoInvite"));
            var details = await ChatDetails.GetAsync(chatId);
            if (details != null)
                Line(Methods.GetLocaleString(lang, details.Username == null ? "captchaSetupPrivate"
                    : details.JoinByRequest ? "captchaSetupApproves" : "captchaSetupOpen"));
            var used = await UsedAsync(chatId);
            var saved = CodeOf((await GroupConfigs.GetAsync(chatId)).Text(ContentKind.Link));
            if (saved != null) Line($"{Methods.GetLocaleString(lang, "captchaSetupSaved")} {Describe(await KindAsync(saved, used), lang)}");
            var direct = used.Where(u => !u.Asks).Take(3).ToList();
            if (direct.Count > 0)
            {
                Line(Methods.GetLocaleString(lang, "captchaSetupDirect"));
                foreach (var link in direct)
                    Line($"• {$"{link.Name} {link.Link.Replace("https://", "")}".Trim().FormatHTML()} ({Methods.ToDisplay(link.LastAtUtc):yyyy-MM-dd})");
            }
            return lines.ToString();
        }

        /// <summary>A new link that asks; null when Telegram refused (the bot may not invite users).</summary>
        internal static async Task<string> MakeLinkAsync(long chatId)
        {
            try
            {
                return (await Bot.Api.CreateChatInviteLink(chatId, name: "Enforcer captcha", createsJoinRequest: true)).InviteLink;
            }
            catch (Exception e) when (Bot.AsApiError(e)?.ErrorCode is 400 or 403)
            {
                LogHelper.Info($"Join captcha: no link made in {chatId}: {e.GetBaseException().Message}");
                return null;
            }
        }
    }
}
