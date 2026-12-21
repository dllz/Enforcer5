using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Helpers
{
    /// <summary>
    /// The button colours, one rule for every menu and message (Daniel, 2026-12-21): green for what is
    /// on or a positive answer (keep, restore, trust, forgive), blue for the way forward, red for what
    /// removes people or data. Navigation (Back, Done, sub-menus), counters, lists and cycles that are
    /// neither stay plain, so the colour keeps meaning something.
    /// </summary>
    internal static class ButtonStyles
    {
        internal const KeyboardButtonStyle Positive = KeyboardButtonStyle.Success;
        internal const KeyboardButtonStyle Forward = KeyboardButtonStyle.Primary;
        internal const KeyboardButtonStyle Removes = KeyboardButtonStyle.Danger;

        /// <summary>A setting's value: green when on, plain when off.</summary>
        internal static KeyboardButtonStyle? On(bool on) => on ? Positive : null;

        /// <summary>What a check does: removing people is red, any other action green, off (null) plain.</summary>
        internal static KeyboardButtonStyle? Action(string action) => action switch
        {
            null or "" or "off" => null,
            "kick" or "tempban" or "ban" => Removes,
            _ => Positive
        };
    }
}
