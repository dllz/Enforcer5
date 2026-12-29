using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Enforcer5.Data
{
    /// <summary>A file or text an admin marked fine for a sign in a group (<c>allowed_content</c>). Never the text: its hash.</summary>
    internal sealed record AllowedItem(string Sign, string TextHash, string MediaUniqueId);

    /// <summary>What a post was found similar to (<c>similar_to_banned</c>): the removed message or file, and the group it was removed in.</summary>
    /// <param name="Kind">text or image.</param>
    /// <param name="Ref">For a text its vector's id, for an image its file's unique id.</param>
    /// <param name="MessageId">The removed message, when known.</param>
    internal sealed record SimilarSource(string Kind, string Ref, long ChatId, long? MessageId = null);

    /// <summary>
    /// Content an admin said was fine (False report; Daniel, 2026-11-26), so the same file or text no longer sets the sign off
    /// in that group (<see cref="Enforcer5.Detection.AllowedContent"/>).
    /// </summary>
    internal interface IAllowedContentRepository
    {
        /// <summary>
        /// Allows in the group what the member's detections of <paramref name="signs"/> between <paramref name="from"/> and
        /// <paramref name="to"/> were about (their text hash and file); returns what was not allowed before.
        /// </summary>
        Task<IReadOnlyList<AllowedItem>> AllowFromDetectionsAsync(long chatId, long userId, DateTimeOffset from, DateTimeOffset to,
            IReadOnlyList<string> signs, long actorId, DateTimeOffset at);

        /// <summary>Everything allowed in the group.</summary>
        Task<IReadOnlyList<AllowedItem>> ForGroupAsync(long chatId);

        /// <summary>The files allowed for <paramref name="sign"/> in at least <paramref name="groups"/> groups: fine everywhere.</summary>
        Task<IReadOnlyList<string>> MediaAllowedInAsync(string sign, int groups);

        /// <summary>
        /// Ignore source on a report (Daniel, 2026-12-29): nothing is compared with these in the group any more. Kept here under
        /// the sign <c>similar_source</c>.
        /// </summary>
        Task IgnoreSourcesAsync(long chatId, IReadOnlyList<SimilarSource> sources, long actorId, DateTimeOffset at);

        /// <summary>The sources ignored, with the group that ignores them.</summary>
        Task<IReadOnlyList<(long ChatId, string Kind, string Ref)>> IgnoredSourcesAsync();
    }
}
