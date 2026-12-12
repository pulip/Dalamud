using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace DtrOverlayPlugin;

/// <summary>
/// Configuration for <see cref="Plugin"/>.
/// </summary>
public sealed class OverlayConfig : IPluginConfiguration
{
    /// <summary>
    /// Gets or sets the config version.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// Gets or sets the user-dragged overlay position, relative to the main viewport.
    /// <c>null</c> means anchored next to the native server info bar.
    /// </summary>
    public Vector2? Position { get; set; }
}

/// <summary>
/// External DTR bar renderer: draws entries provided by Dalamud as a movable ImGui overlay
/// anchored next to the native server info bar (which is left untouched).
/// </summary>
public sealed class Plugin : IDalamudPlugin, IDtrBarRenderer
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly IDtrBar dtrBar;
    private readonly IPluginLog log;
    private readonly OverlayConfig config;

    private readonly Dictionary<string, float> stableWidths = [];
    private readonly Dictionary<string, (Vector2 Min, Vector2 Max)> prevBounds = [];

    private bool showConfig;
    private bool dragging;
    private bool dragMoved;
    private Vector2 dragStartMouse;
    private Vector2 dragStartWindow;

    public Plugin(IDalamudPluginInterface pluginInterface, IDtrBar dtrBar, IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.dtrBar = dtrBar;
        this.log = log;
        this.config = pluginInterface.GetPluginConfig() as OverlayConfig ?? new OverlayConfig();

        pluginInterface.UiBuilder.Draw += this.DrawConfigWindow;
        pluginInterface.UiBuilder.OpenConfigUi += () => this.showConfig = true;

        if (!dtrBar.TryRegisterRenderer(this))
            log.Warning("DTR Overlay: another DTR renderer is already registered; overlay will not be drawn.");
    }

    public void Dispose()
    {
        this.pluginInterface.UiBuilder.Draw -= this.DrawConfigWindow;
        this.dtrBar.UnregisterRenderer(this);
    }

    /// <inheritdoc/>
    public void Draw(DtrBarRenderContext context)
    {
        var entries = context.Entries;
        if (entries.Count == 0)
            return;

        var swapDirection = context.SwapDirection;
        var spacing = context.Spacing * context.NativeScale;

        Vector2 anchor;
        Vector2 pivot;
        if (this.config.Position is { } savedPosition)
        {
            anchor = savedPosition;
            pivot = Vector2.Zero;
        }
        else
        {
            anchor = new Vector2(
                swapDirection ? context.NativeRight + spacing : context.NativeLeft - spacing,
                context.NativeTop);
            pivot = swapDirection ? Vector2.Zero : new Vector2(1, 0);
        }

        var flags = ImGuiWindowFlags.NoTitleBar |
                    ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoResize |
                    ImGuiWindowFlags.NoScrollbar |
                    ImGuiWindowFlags.NoCollapse |
                    ImGuiWindowFlags.NoSavedSettings |
                    ImGuiWindowFlags.AlwaysAutoResize |
                    ImGuiWindowFlags.NoBackground |
                    ImGuiWindowFlags.NoFocusOnAppearing |
                    ImGuiWindowFlags.NoNav |
                    ImGuiWindowFlags.NoBringToFrontOnFocus;

        // Keep the game mouse path untouched unless an entry is actually interactive.
        if (!entries.Any(entry => entry.OnClick != null || entry.Tooltip != null))
            flags |= ImGuiWindowFlags.NoMouseInputs;

        ImGuiHelpers.SetNextWindowPosRelativeMainViewport(anchor, ImGuiCond.Always, pivot);

        if (!ImGui.Begin("DalamudDtrBarOverlay", flags))
        {
            ImGui.End();
            return;
        }

        try
        {
            var drawParams = new SeStringDrawParams
            {
                WrapWidth = float.PositiveInfinity,
                Edge = true,
            };

            // Clicks are invoked after drag handling below, so that a press that turned
            // into a drag of the overlay does not also trigger an entry click.
            IReadOnlyDtrBarEntry? pendingClickEntry = null;
            MouseClickType? pendingClickType = null;

            for (var n = 0; n < entries.Count; n++)
            {
                // In the default (right-to-left) layout, the first entry in the list sits
                // closest to the vanilla bar, so the visual order on screen is reversed.
                var entry = swapDirection ? entries[n] : entries[entries.Count - 1 - n];
                var text = entry.Text;
                if (text == null)
                    continue;

                if (n > 0)
                    ImGui.SameLine(0, spacing);

                var result = ImGuiHelpers.SeStringWrapped(text.Encode(), drawParams);
                var size = result.Size;
                var rectMin = ImGui.GetItemRectMin();

                // Stabilize the layout width: grow immediately when the text gets wider, but
                // shrink slowly, so frequent width changes don't shift entries back and forth
                // under a stationary mouse.
                var minimumWidth = entry.MinimumWidth * context.NativeScale;
                this.stableWidths.TryGetValue(entry.Title, out var stableWidth);
                var effectiveWidth = MathF.Max(size.X, MathF.Max(minimumWidth, stableWidth));
                this.stableWidths[entry.Title] = MathF.Max(size.X, stableWidth - 0.5f);

                if (effectiveWidth > size.X)
                {
                    ImGui.SameLine();
                    ImGui.Dummy(new Vector2(effectiveWidth - size.X, size.Y));
                }

                var itemHovered = ImGui.IsItemHovered();

                var hadPrevBounds = this.prevBounds.TryGetValue(entry.Title, out var prev);
                var rectMax = new Vector2(rectMin.X + effectiveWidth, rectMin.Y + size.Y);
                this.prevBounds[entry.Title] = (rectMin, rectMax);

                // Hover can drop out for a frame when the layout shifts under a stationary mouse.
                // Treat the previous frame's rect, slightly expanded, as still hovered to avoid
                // cursor/tooltip flicker from such one-frame dropouts.
                var mousePos = ImGui.GetMousePos();
                var manualHover = hadPrevBounds &&
                                  mousePos.X >= prev.Min.X - 4 && mousePos.X <= prev.Max.X + 4 &&
                                  mousePos.Y >= prev.Min.Y - 2 && mousePos.Y <= prev.Max.Y + 2;

                var hovered = itemHovered || manualHover;
                MouseClickType? buttonClick = null;
                if (entry.OnClick != null)
                {
                    var cursorBackup = ImGui.GetCursorScreenPos();
                    ImGui.SetCursorScreenPos(rectMin);
                    ImGui.InvisibleButton($"##dtr_{entry.Title}", new Vector2(effectiveWidth, size.Y));
                    hovered = ImGui.IsItemHovered() || manualHover;
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
                        buttonClick = MouseClickType.Left;
                    else if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
                        buttonClick = MouseClickType.Right;
                    ImGui.SetCursorScreenPos(cursorBackup);
                }

                if (hovered && !this.dragging && entry.Tooltip is { } tooltip)
                {
                    using (ImRaii.Tooltip())
                    {
                        ImGuiHelpers.SeStringWrapped(tooltip.Encode(), drawParams);
                    }
                }

                if (hovered && entry.OnClick != null)
                {
                    if (!this.dragging)
                        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

                    // Only release-clicks on the invisible button count, so that pressing
                    // and then dragging the overlay does not also trigger entry clicks.
                    if (buttonClick != null && pendingClickEntry == null)
                    {
                        pendingClickEntry = entry;
                        pendingClickType = buttonClick.Value;
                    }
                }
            }

            // Dragging the overlay anywhere moves it to a free, persisted position.
            // A press that moved past the threshold counts as a drag, not as an entry click.
            var windowPos = ImGui.GetWindowPos();
            var currentMousePos = ImGui.GetMousePos();
            if (!this.dragging && ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                this.dragging = true;
                this.dragMoved = false;
                this.dragStartMouse = currentMousePos;
                this.dragStartWindow = windowPos;
            }

            var suppressPendingClick = false;
            if (this.dragging)
            {
                if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
                {
                    var delta = currentMousePos - this.dragStartMouse;
                    if (!this.dragMoved && delta.Length() > 4)
                        this.dragMoved = true;

                    if (this.dragMoved)
                    {
                        var newPos = this.dragStartWindow + delta;
                        ImGui.SetWindowPos(newPos);
                        this.config.Position = newPos - ImGuiHelpers.MainViewport.Pos;
                    }

                    suppressPendingClick = this.dragMoved;
                }
                else
                {
                    suppressPendingClick = this.dragMoved;
                    this.dragging = false;
                    if (this.dragMoved)
                        this.pluginInterface.SavePluginConfig(this.config);
                    this.dragMoved = false;
                }
            }

            if (pendingClickEntry is { OnClick: { } onClick } && pendingClickType is { } clickType && !suppressPendingClick)
            {
                try
                {
                    var io = ImGui.GetIO();
                    onClick(
                        new DtrInteractionEvent
                        {
                            ClickType = clickType,
                            ModifierKeys = (io.KeyAlt ? ClickModifierKeys.Alt : 0) |
                                           (io.KeyCtrl ? ClickModifierKeys.Ctrl : 0) |
                                           (io.KeyShift ? ClickModifierKeys.Shift : 0),
                            Position = ImGui.GetMousePos(),
                        });
                }
                catch (Exception ex)
                {
                    this.log.Error(ex, $"Error handling DTR overlay click for {pendingClickEntry.Title}");
                }
            }

            // Drop stabilization/bounds state for entries that are no longer visible.
            var liveTitles = new HashSet<string>(entries.Select(entry => entry.Title));
            foreach (var key in this.stableWidths.Keys.Where(key => !liveTitles.Contains(key)).ToList())
                this.stableWidths.Remove(key);
            foreach (var key in this.prevBounds.Keys.Where(key => !liveTitles.Contains(key)).ToList())
                this.prevBounds.Remove(key);
        }
        finally
        {
            ImGui.End();
        }
    }

    private void DrawConfigWindow()
    {
        if (!this.showConfig)
            return;

        if (ImGui.Begin("DTR Overlay###DtrOverlayConfig", ref this.showConfig))
        {
            ImGui.TextWrapped("Plugin entries are drawn as a movable overlay next to the server info bar. Drag the overlay to move it freely.");
            if (ImGui.Button("Reset overlay position"))
            {
                this.config.Position = null;
                this.pluginInterface.SavePluginConfig(this.config);
            }
        }

        ImGui.End();
    }
}
