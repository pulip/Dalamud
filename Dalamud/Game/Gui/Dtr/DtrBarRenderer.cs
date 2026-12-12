using System.Collections.Generic;

using Dalamud.Plugin.Services;

namespace Dalamud.Game.Gui.Dtr;

/// <summary>
/// Renders DTR bar entries externally (e.g. as an ImGui overlay) instead of the native server info bar nodes.
/// Register an implementation via <see cref="IDtrBar.TryRegisterRenderer"/>; while a renderer is registered,
/// Dalamud does not create native DTR nodes for plugin entries and instead calls this renderer every frame
/// with a snapshot of the currently visible entries.
/// </summary>
public interface IDtrBarRenderer
{
    /// <summary>
    /// Draws the given DTR bar entries. Called on the ImGui draw thread while the native server info bar is visible.
    /// </summary>
    /// <param name="context">Snapshot of the entries to draw, plus layout information.</param>
    void Draw(DtrBarRenderContext context);
}

/// <summary>
/// Snapshot passed to an <see cref="IDtrBarRenderer"/> each frame.
/// </summary>
public sealed class DtrBarRenderContext
{
    /// <summary>
    /// Gets the entries to draw: registered entries that are shown, not hidden by the user, and have text,
    /// in configured bar order (first entry closest to the native bar in the default layout direction).
    /// </summary>
    public required IReadOnlyList<IReadOnlyDtrBarEntry> Entries { get; init; }

    /// <summary>
    /// Gets the configured spacing between DTR entries, in native (logical) units.
    /// Multiply by <see cref="NativeScale"/> to get screen pixels.
    /// </summary>
    public required int Spacing { get; init; }

    /// <summary>
    /// Gets a value indicating whether the bar direction is swapped (entries expand rightwards from the native bar).
    /// </summary>
    public required bool SwapDirection { get; init; }

    /// <summary>
    /// Gets the left edge of the native server info bar entries, in screen coordinates.
    /// </summary>
    public required float NativeLeft { get; init; }

    /// <summary>
    /// Gets the right edge of the native server info bar entries, in screen coordinates.
    /// </summary>
    public required float NativeRight { get; init; }

    /// <summary>
    /// Gets the top edge of the native server info bar entries, in screen coordinates.
    /// </summary>
    public required float NativeTop { get; init; }

    /// <summary>
    /// Gets the scale factor converting native (logical) units to screen pixels.
    /// </summary>
    public required float NativeScale { get; init; }
}
