using Telegram.Bot.Types.ReplyMarkups;

namespace Enforcer5.Helpers
{
    /// <summary>
    /// The button colours, one rule for every menu and message (Daniel, 2026-12-21): green for a positive
    /// answer or a screen's main switch when on, blue for the way forward, red for what removes people or
    /// data. Colour is the exception (Daniel, 2026-12-23): it calls out the one or two buttons that matter,
    /// never every choice in a message, and where nothing stands out by itself one button is picked. Other
    /// on/off values stay plain (their text says it), as do navigation, counters, lists and cycles.
    /// </summary>
    internal static class ButtonStyles
    {
        internal const KeyboardButtonStyle Positive = KeyboardButtonStyle.Success;
        internal const KeyboardButtonStyle Forward = KeyboardButtonStyle.Primary;
        internal const KeyboardButtonStyle Removes = KeyboardButtonStyle.Danger;

        /// <summary>A screen's main switch: green when on, plain when off. Not for every on/off value on it.</summary>
        internal static KeyboardButtonStyle? On(bool on) => on ? Positive : null;

        /// <summary>What a check does: removing people is red, any other action or off (null) plain.</summary>
        internal static KeyboardButtonStyle? Action(string action) => action switch
        {
            "kick" or "tempban" or "ban" => Removes,
            _ => null
        };
    }
}
