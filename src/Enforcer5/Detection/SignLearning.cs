using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Enforcer5.Data;
using Enforcer5.Helpers;

namespace Enforcer5.Detection
{
    /// <summary>
    /// Detection learns from False reports which of its signs a group does not want (Daniel, 2026-11-26). Each night, per
    /// group and sign: when at least <see cref="MinFine"/> of the sign's reports and actions were marked false since the
    /// sign's last change (in the last 30 days), and under <see cref="MaxBadShare"/> of the decisions about it confirmed it,
    /// its setting goes down one level (<see cref="StepDown"/>): acting on its own → reporting (deleting still, if it did),
    /// deleting → reporting only, reporting → only counting towards the score. Never lower, never off.
    /// <para>
    /// Applied at once with Undo and Keep, as the other changes (<see cref="TrustLearning"/>); proposed only while the group
    /// is only watching. A change an admin undid is left alone for <see cref="TrustLearning.DecisionsOver"/>. The admins'
    /// own filter rules and the old checks (ported) are theirs and never changed.
    /// </para>
    /// </summary>
    internal static class SignLearning
    {
        internal const int MinFine = 5;
        internal const double MaxBadShare = 0.3;
        internal const string Reason = "false_reports";

        private static readonly string[] Acting = { "warn", "mute", "tempmute", "kick", "tempban", "ban" };

        /// <summary>How strongly a setting acts: 3 acts on its own, 2 deletes, 1 reports, 0 only scores. Pure.</summary>
        internal static int Level(SignPolicy policy) =>
            Acting.Contains(policy.Action) ? 3
            : policy.Delete || policy.DeleteNewcomers || policy.Action == "delete" ? 2
            : policy.Report || policy.Action == "report" ? 1
            : 0;

        /// <summary>The setting one level down; null at the bottom (only scoring) or for a sign that is off. Pure.</summary>
        internal static SignPolicy StepDown(SignPolicy policy)
        {
            if (!policy.Enabled) return null;
            return Level(policy) switch
            {
                3 => policy with { Action = "report", Report = true },
                2 => policy with { Action = "report", Report = true, Delete = false, DeleteNewcomers = false },
                1 => policy with { Action = "score", Report = false },
                _ => null
            };
        }

        /// <summary>Whether the decisions about a sign say it is mostly wrong in the group. Pure.</summary>
        internal static bool MostlyFalse(int fine, int bad) => fine >= MinFine && bad < (fine + bad) * MaxBadShare;

        /// <summary>The signs learning may change: the engine's own, not the old checks' nor the admins' filter rules.</summary>
        internal static bool Learnable(string sign) =>
            !sign.StartsWith(SignCatalog.FilterPrefix, StringComparison.Ordinal) && SignCatalog.Get(sign) is { Ported: false };

        /// <summary>The nightly look at the group's signs. Each change is its own message to the admins.</summary>
        internal static async Task LearnAsync(long chatId, DateTimeOffset now)
        {
            var over = now - TrustLearning.DecisionsOver;
            var adjustments = await Repositories.DetectionLearning.SignAdjustmentsAsync(chatId, over);
            foreach (var sign in (await Repositories.DetectionLearning.SignVerdictsAsync(chatId, over)).Select(v => v.Sign).Where(Learnable))
            {
                var mine = adjustments.Where(a => a.SignName == sign).ToList();
                if (mine.Any(a => a.UndoneAt != null || a.Reason == "reset")) continue; // an admin wants it as it was
                // Only what was decided since its last change counts towards the next.
                var since = mine.Count > 0 ? mine.Max(a => a.MadeAt) : over;
                var counted = (await Repositories.DetectionLearning.SignVerdictsAsync(chatId, since)).FirstOrDefault(v => v.Sign == sign);
                if (counted == null || !MostlyFalse(counted.Fine, counted.Bad)) continue;
                await StepDownAsync(chatId, sign, counted, now);
            }
        }

        private static async Task StepDownAsync(long chatId, string sign, SignVerdicts verdicts, DateTimeOffset now)
        {
            var engine = (await DetectionSettings.GetAsync(chatId)).Engine;
            var current = engine.For(sign);
            if (StepDown(current) is not { } lower) return;
            var watching = engine.Observing(now);
            if (!watching)
                await DetectionSettings.UpdateAsync(chatId, p => p with
                {
                    Engine = p.Engine with { Signs = new Dictionary<string, SignPolicy>(p.Engine.Signs) { [sign] = lower } }
                });
            var id = await Repositories.DetectionLearning.AddSignAdjustmentAsync(chatId, sign, Reason, Level(current), Level(lower),
                JsonSerializer.Serialize(current), !watching, now);
            var lang = Methods.GetGroupLanguage(chatId).Doc;
            var text = Methods.GetLocaleStringNoFormat(lang, "learnSign", (await DetectionReports.TitleAsync(chatId)).FormatHTML(),
                DetectionReports.SignLabel(lang, sign).FormatHTML(), verdicts.Fine, verdicts.Bad,
                Methods.GetLocaleString(lang, $"learnSignLevel_{Level(lower)}"), Methods.GetLocaleString(lang, $"learnSignLevel_{Level(current)}"));
            await TrustLearning.NotifyAsync(chatId, TrustLearning.Watching(lang, text, engine, watching), watching ? null : id);
        }

        /// <summary>Puts back the setting an adjustment replaced, if the sign is still where the adjustment left it. False otherwise.</summary>
        internal static async Task<bool> UndoAsync(Adjustment adjustment)
        {
            var sign = adjustment.SignName;
            var current = (await DetectionSettings.GetAsync(adjustment.ChatId)).Engine.For(sign);
            if (Level(current) != adjustment.ToValue || Restored(adjustment) is not { } before) return false;
            await DetectionSettings.UpdateAsync(adjustment.ChatId, p => p with
            {
                Engine = p.Engine with { Signs = new Dictionary<string, SignPolicy>(p.Engine.Signs) { [sign] = before } }
            });
            return true;
        }

        /// <summary>Undo all: each sign learning changed goes back to what it was before its first change still in place.</summary>
        internal static async Task ResetAsync(long chatId, DateTimeOffset now)
        {
            var applied = (await Repositories.DetectionLearning.SignAdjustmentsAsync(chatId, DateTimeOffset.MinValue.AddYears(1)))
                .Where(a => a.Applied && a.UndoneAt == null && a.Reason == Reason).ToList();
            foreach (var group in applied.GroupBy(a => a.SignName))
            {
                var first = group.OrderBy(a => a.MadeAt).First();
                var latest = group.OrderBy(a => a.MadeAt).Last();
                var current = (await DetectionSettings.GetAsync(chatId)).Engine.For(group.Key);
                if (Level(current) != latest.ToValue || Restored(first) is not { } before) continue; // changed by an admin since
                await DetectionSettings.UpdateAsync(chatId, p => p with
                {
                    Engine = p.Engine with { Signs = new Dictionary<string, SignPolicy>(p.Engine.Signs) { [group.Key] = before } }
                });
                await Repositories.DetectionLearning.AddSignAdjustmentAsync(chatId, group.Key, "reset", Level(current), Level(before),
                    JsonSerializer.Serialize(current), true, now);
            }
        }

        private static SignPolicy Restored(Adjustment adjustment)
        {
            if (string.IsNullOrEmpty(adjustment.FromPolicy)) return null;
            try
            {
                return JsonSerializer.Deserialize<SignPolicy>(adjustment.FromPolicy);
            }
            catch (JsonException)
            {
                return null; // nothing to put back
            }
        }
    }
}
