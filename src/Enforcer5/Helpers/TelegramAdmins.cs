using System;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Enforcer5.Helpers
{
    /// <summary>
    /// Making members admins in Telegram itself, and taking that away again (/elevate, /deelevate). Telegram lets a bot
    /// give only rights it has, and change only admins it made.
    /// </summary>
    internal static class TelegramAdmins
    {
        /// <summary>Whether the bot may add admins in the group and the person is a member who is not one yet.</summary>
        internal static bool CanPromote(long chatId, long userId)
        {
            try
            {
                return Member(chatId, Bot.Me.Id) is ChatMemberAdministrator { CanPromoteMembers: true } &&
                       Member(chatId, userId) is ChatMemberMember or ChatMemberRestricted { IsMember: true };
            }
            catch (Exception e)
            {
                // Someone Telegram does not know in the group: they can only be elevated in the bot.
                LogHelper.Info($"Whether {userId} can be made an admin in {chatId}: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// Makes them an admin with every right the bot has, except adding admins and being anonymous. False when Telegram
        /// refused.
        /// </summary>
        internal static bool Promote(long chatId, long userId)
        {
            try
            {
                if (Member(chatId, Bot.Me.Id) is not ChatMemberAdministrator { CanPromoteMembers: true } me) return false;
                Bot.Api.PromoteChatMember(chatId, userId,
                    canManageChat: true, // what makes them an admin when the bot has no other right to give
                    canDeleteMessages: me.CanDeleteMessages, canManageVideoChats: me.CanManageVideoChats,
                    canRestrictMembers: me.CanRestrictMembers, canChangeInfo: me.CanChangeInfo, canInviteUsers: me.CanInviteUsers,
                    canPinMessages: me.CanPinMessages == true, canManageTopics: me.CanManageTopics == true,
                    canPostStories: me.CanPostStories, canEditStories: me.CanEditStories, canDeleteStories: me.CanDeleteStories,
                    canManageTags: me.CanManageTags == true).GetAwaiter().GetResult();
                return true;
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Making {userId} an admin in {chatId}");
                return false;
            }
        }

        /// <summary>Takes their Telegram admin away if the bot may: an admin someone else made is left alone.</summary>
        internal static void Demote(long chatId, long userId)
        {
            try
            {
                if (Member(chatId, userId) is not ChatMemberAdministrator { CanBeEdited: true }) return;
                // No right given: no admin any more.
                Bot.Api.PromoteChatMember(chatId, userId).GetAwaiter().GetResult();
                AdminDirectory.Demoted(chatId, userId);
            }
            catch (Exception e) when (TelegramErrors.Find(e)?.ErrorCode == 400)
            {
                // Not known in the group, or Telegram refused: the elevation in the bot is gone either way.
                LogHelper.Info($"Taking {userId}'s admin in {chatId} away: {e.Message}");
            }
            catch (Exception e)
            {
                ErrorReporter.Report(e, $"Taking {userId}'s admin in {chatId} away");
            }
        }

        private static ChatMember Member(long chatId, long userId) => Bot.Api.GetChatMember(chatId, userId).GetAwaiter().GetResult();
    }
}
