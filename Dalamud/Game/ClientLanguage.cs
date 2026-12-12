using Dalamud.Utility;

namespace Dalamud.Game;

/// <summary>
/// Enum describing the language the game loads in.
/// </summary>
[Api16ToDo("Use Dalamud.Common.ClientLanguage")]
public enum ClientLanguage
{
    /// <summary>
    /// Indicating a Japanese game client.
    /// </summary>
    Japanese,

    /// <summary>
    /// Indicating an English game client.
    /// </summary>
    English,

    /// <summary>
    /// Indicating a German game client.
    /// </summary>
    German,

    /// <summary>
    /// Indicating a French game client.
    /// </summary>
    French,

    /// <summary>
    /// Indicating a Korean game client.
    /// </summary>
    Korean,

    /// <summary>
    /// Indicating a Simplified Chinese game client.
    /// </summary>
    /// <remarks>
    /// Appended after <see cref="Korean"/> so existing numeric values keep their meaning. The game's
    /// own language IDs are JA0 EN1 DE2 FR3 CS4 CT5 KO6, which diverge from this enum for Korean and
    /// later; boundaries must remap instead of casting. Kept in sync with
    /// <c>Dalamud.Common.ClientLanguage</c>.
    /// </remarks>
    ChineseSimplified,

    /// <summary>
    /// Indicating a Traditional Chinese game client.
    /// </summary>
    /// <remarks>
    /// Appended after <see cref="Korean"/>; see <see cref="ChineseSimplified"/> for the ID divergence.
    /// </remarks>
    ChineseTraditional,
}
