using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Numerics;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.IoC;
using Dalamud.IoC.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;

using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Dalamud.Game.Gui.Dtr;

/// <summary>
/// Class used to interface with the server info bar.
/// </summary>
/// <remarks>
/// Plugin entries are not inserted into the native <c>_DTR</c> addon. The native addon is left untouched,
/// and entries are rendered as an ImGui overlay anchored to the native server info bar instead.
/// </remarks>
[ServiceManager.EarlyLoadedService]
internal sealed unsafe class DtrBar : IInternalDisposableService, IDtrBar
{
    private const uint BaseNodeId = 1000;

    private static readonly ModuleLog Log = ModuleLog.Create<DtrBar>();

    [ServiceManager.ServiceDependency]
    private readonly Framework framework = Service<Framework>.Get();

    [ServiceManager.ServiceDependency]
    private readonly GameGui gameGui = Service<GameGui>.Get();

    [ServiceManager.ServiceDependency]
    private readonly DalamudConfiguration configuration = Service<DalamudConfiguration>.Get();

    [ServiceManager.ServiceDependency]
    private readonly AddonLifecycle addonLifecycle = Service<AddonLifecycle>.Get();

    private readonly AddonLifecycleEventListener dtrPreFinalizeListener;

    private readonly ReaderWriterLockSlim entriesLock = new();
    private readonly List<DtrBarEntry> entries = [];

    private ImmutableList<IReadOnlyDtrBarEntry>? entriesReadOnlyCopy;

    private InterfaceManager? interfaceManager;

    private bool dtrSnapshotVisible;
    private float dtrLeft;
    private float dtrRight;
    private float dtrTop;
    private float dtrScale = 1f;

    [ServiceManager.ServiceConstructor]
    private DtrBar()
    {
        this.dtrPreFinalizeListener = new AddonLifecycleEventListener(AddonEvent.PreFinalize, "_DTR", this.PreFinalize);

        this.addonLifecycle.RegisterListener(this.dtrPreFinalizeListener);

        this.framework.Update += this.Update;

        this.configuration.DtrOrder ??= [];
        this.configuration.DtrIgnore ??= [];
        this.configuration.QueueSave();
    }

    /// <inheritdoc/>
    public IReadOnlyList<IReadOnlyDtrBarEntry> Entries
    {
        get
        {
            var erc = this.entriesReadOnlyCopy;
            if (erc is null)
            {
                this.entriesLock.EnterReadLock();
                this.entriesReadOnlyCopy = erc = [.. this.entries];
                this.entriesLock.ExitReadLock();
            }

            return erc;
        }
    }

    /// <summary>
    /// Get a DTR bar entry.
    /// This allows you to add your own text, and users to sort it.
    /// </summary>
    /// <param name="plugin">Plugin that owns the DTR bar, or <c>null</c> if owned by Dalamud.</param>
    /// <param name="title">A user-friendly name for sorting.</param>
    /// <param name="text">The text the entry shows.</param>
    /// <returns>The entry object used to update, hide and remove the entry.</returns>
    /// <exception cref="ArgumentException">Thrown when an entry with the specified title exists.</exception>
    public IDtrBarEntry Get(LocalPlugin? plugin, string title, SeString? text = null)
    {
        this.entriesLock.EnterUpgradeableReadLock();

        foreach (var existingEntry in this.entries)
        {
            if (existingEntry.Title == title)
            {
                if (existingEntry.ShouldBeRemoved)
                {
                    if (plugin == existingEntry.OwnerPlugin)
                    {
                        Log.Debug(
                            "Reviving entry: {what}; owner: {plugin}({pluginId})",
                            title,
                            plugin?.InternalName,
                            plugin?.EffectiveWorkingPluginId);
                    }
                    else
                    {
                        Log.Debug(
                            "Reviving entry: {what}; old owner: {old}({oldId}); new owner: {new}({newId})",
                            title,
                            existingEntry.OwnerPlugin?.InternalName,
                            existingEntry.OwnerPlugin?.EffectiveWorkingPluginId,
                            plugin?.InternalName,
                            plugin?.EffectiveWorkingPluginId);
                        existingEntry.OwnerPlugin = plugin;
                    }

                    existingEntry.ShouldBeRemoved = false;
                }

                this.entriesLock.ExitUpgradeableReadLock();
                if (plugin == existingEntry.OwnerPlugin)
                    return existingEntry;

                Log.Debug(
                    "Entry already has a different owner: {what}; owner: {old}({oldId}); requester: {new}({newId})",
                    title,
                    existingEntry.OwnerPlugin?.InternalName,
                    existingEntry.OwnerPlugin?.EffectiveWorkingPluginId,
                    plugin?.InternalName,
                    plugin?.EffectiveWorkingPluginId);
                throw new ArgumentException("An entry with the same title already exists.");
            }
        }

        this.entriesLock.EnterWriteLock();
        var entry = new DtrBarEntry(this.configuration, title, null) { Text = text, OwnerPlugin = plugin };
        this.entries.Add(entry);
        Log.Debug(
            "Adding entry: {what}; owner: {owner}({id})",
            title,
            plugin?.InternalName,
            plugin?.EffectiveWorkingPluginId);

        // Add the entry to the end of the order list, if it's not there already.
        var dtrOrder = this.configuration.DtrOrder ??= [];
        if (!dtrOrder.Contains(entry.Title))
            dtrOrder.Add(entry.Title);
        this.ApplySortUnsafe(dtrOrder);

        this.entriesReadOnlyCopy = null;
        this.entriesLock.ExitWriteLock();

        this.entriesLock.ExitUpgradeableReadLock();
        return entry;
    }

    /// <inheritdoc/>
    public IDtrBarEntry Get(string title, SeString? text = null) => this.Get(null, title, text);

    /// <summary>
    /// Removes a DTR bar entry from the system.
    /// </summary>
    /// <param name="plugin">Plugin that owns the DTR bar, or <c>null</c> if owned by Dalamud.</param>
    /// <param name="title">Title of the entry to remove, or <c>null</c> to remove all entries under the plugin.</param>
    /// <remarks>Remove operation is not immediate. If you try to add right after removing, the operation may fail.
    /// </remarks>
    public void Remove(LocalPlugin? plugin, string? title)
    {
        this.entriesLock.EnterUpgradeableReadLock();

        foreach (var entry in this.entries)
        {
            if ((title is null || entry.Title == title) && (plugin is null || entry.OwnerPlugin == plugin))
            {
                if (!entry.ShouldBeRemoved)
                {
                    Log.Debug("Queueing entry for removal: {what}", entry.Title);
                    entry.Remove();
                }
                else
                {
                    Log.Debug("Entry is already marked for removal: {what}", entry.Title);
                }

                break;
            }
        }

        this.entriesLock.ExitUpgradeableReadLock();
    }

    /// <inheritdoc/>
    public void Remove(string title) => this.Remove(null, title);

    /// <inheritdoc/>
    void IInternalDisposableService.DisposeService()
    {
        this.addonLifecycle.UnregisterListener(this.dtrPreFinalizeListener);

        if (this.interfaceManager != null)
            this.interfaceManager.Draw -= this.DrawOverlay;

        this.framework.Update -= this.Update;

        this.entriesLock.EnterWriteLock();
        this.entries.Clear();
        this.entriesReadOnlyCopy = null;
        this.entriesLock.ExitWriteLock();
    }

    /// <summary>
    /// Check whether an entry with the specified title exists.
    /// </summary>
    /// <param name="title">The title to check for.</param>
    /// <returns>Whether an entry with that title is registered.</returns>
    internal bool HasEntry(string title)
    {
        var found = false;

        this.entriesLock.EnterReadLock();
        for (var i = 0; i < this.entries.Count && !found; i++)
            found = this.entries[i].Title == title;
        this.entriesLock.ExitReadLock();

        return found;
    }

    /// <summary>
    /// Dirty the DTR bar entry with the specified title.
    /// </summary>
    /// <param name="title">Title of the entry to dirty.</param>
    /// <returns>Whether the entry was found.</returns>
    internal bool MakeDirty(string title)
    {
        var found = false;

        this.entriesLock.EnterReadLock();
        for (var i = 0; i < this.entries.Count && !found; i++)
        {
            found = this.entries[i].Title == title;
            if (found)
                this.entries[i].Dirty = true;
        }

        this.entriesLock.ExitReadLock();

        return found;
    }

    /// <summary>
    /// Reapply the DTR entry ordering from <see cref="DalamudConfiguration"/>.
    /// </summary>
    internal void ApplySort()
    {
        this.entriesLock.EnterWriteLock();
        this.ApplySortUnsafe(this.configuration.DtrOrder ??= []);
        this.entriesLock.ExitWriteLock();
    }

    private void ApplySortUnsafe(List<string> dtrOrder)
    {
        // Sort the current entry list, based on the order in the configuration.
        var positions = dtrOrder
                        .Select(entry => (entry, index: dtrOrder.IndexOf(entry)))
                        .ToDictionary(x => x.entry, x => x.index);

        this.entries.Sort((x, y) =>
        {
            var xPos = positions.TryGetValue(x.Title, out var xIndex) ? xIndex : int.MaxValue;
            var yPos = positions.TryGetValue(y.Title, out var yIndex) ? yIndex : int.MaxValue;
            return xPos.CompareTo(yPos);
        });
        this.entriesReadOnlyCopy = null;
    }

    private AtkUnitBase* GetDtr() => this.gameGui.GetAddonByName("_DTR"u8).Struct;

    private void Update(IFramework unused)
    {
        // InterfaceManager is not a constructor dependency of this early-loaded service;
        // subscribe to its draw event lazily as soon as it becomes available.
        if (this.interfaceManager == null)
        {
            var interfaceManager = Service<InterfaceManager>.GetNullable();
            if (interfaceManager != null)
            {
                this.interfaceManager = interfaceManager;
                interfaceManager.Draw += this.DrawOverlay;
            }
        }

        this.entriesLock.EnterUpgradeableReadLock();
        for (var i = 0; i < this.entries.Count; i++)
        {
            if (!this.entries[i].ShouldBeRemoved)
                continue;

            Log.Debug("Removing entry from Framework.Update: {what}", this.entries[i].Title);
            this.entriesLock.EnterWriteLock();
            this.entries.RemoveAt(i);
            this.entriesReadOnlyCopy = null;
            this.entriesLock.ExitWriteLock();
            i--;
        }

        this.entriesLock.ExitUpgradeableReadLock();

        this.UpdateDtrSnapshot();
    }

    /// <summary>
    /// Capture the screen-space bounds of the vanilla server info bar entries, without modifying them.
    /// </summary>
    private void UpdateDtrSnapshot()
    {
        this.dtrSnapshotVisible = false;

        var dtr = this.GetDtr();
        if (dtr == null || dtr->RootNode == null || dtr->UldManager.NodeList == null)
            return;

        if (!dtr->RootNode->IsVisible())
            return;

        var left = float.MaxValue;
        var right = float.MinValue;
        var top = float.MaxValue;
        var scale = 1f;
        var found = false;

        for (var i = 0; i < dtr->UldManager.NodeListCount; i++)
        {
            var node = dtr->UldManager.NodeList[i];
            if (node == null || !node->IsVisible())
                continue;

            if (node->NodeId >= BaseNodeId)
                continue;

            var nodeType = node->Type;
            if (!((nodeType == NodeType.Res || (ushort)nodeType >= 1000) &&
                  (node->ChildNode == null || node->ChildNode->IsVisible())))
                continue;

            var width = node->GetWidth();
            left = MathF.Min(left, node->ScreenX);
            right = MathF.Max(right, node->ScreenX + width);
            top = MathF.Min(top, node->ScreenY);
            if (node->Width > 0)
                scale = width / (float)node->Width;
            found = true;
        }

        if (!found)
            return;

        this.dtrLeft = left;
        this.dtrRight = right;
        this.dtrTop = top;
        this.dtrScale = scale > 0 ? scale : 1f;
        this.dtrSnapshotVisible = true;
    }

    private void DrawOverlay()
    {
        if (this.gameGui.GameUiHidden || !this.dtrSnapshotVisible)
            return;

        List<DtrBarEntry> visible;
        this.entriesLock.EnterReadLock();
        try
        {
            visible = [.. this.entries.Where(
                entry => !entry.ShouldBeRemoved && entry.Shown && !entry.UserHidden && entry.Text != null)];
        }
        finally
        {
            this.entriesLock.ExitReadLock();
        }

        if (visible.Count == 0)
            return;

        var swapDirection = this.configuration.DtrSwapDirection;
        var spacing = this.configuration.DtrSpacing * this.dtrScale;
        var anchor = new Vector2(
            swapDirection ? this.dtrRight + spacing : this.dtrLeft - spacing,
            this.dtrTop);
        var pivot = swapDirection ? Vector2.Zero : new Vector2(1, 0);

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
        if (!visible.Any(entry => entry.OnClick != null || entry.Tooltip != null))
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

            for (var n = 0; n < visible.Count; n++)
            {
                // In the default (right-to-left) layout, the first entry in the list sits
                // closest to the vanilla bar, so the visual order on screen is reversed.
                var entry = swapDirection ? visible[n] : visible[visible.Count - 1 - n];
                var text = entry.Text;
                if (text == null)
                    continue;

                if (n > 0)
                    ImGui.SameLine(0, spacing);

                var result = ImGuiHelpers.SeStringWrapped(text.Encode(), drawParams);
                var size = result.Size;
                var hovered = ImGui.IsItemHovered();
                var rectMin = ImGui.GetItemRectMin();

                var minimumWidth = entry.MinimumWidth * this.dtrScale;
                if (size.X < minimumWidth)
                {
                    ImGui.SameLine();
                    ImGui.Dummy(new Vector2(minimumWidth - size.X, size.Y));
                }

                entry.LastScreenMin = rectMin;
                entry.LastScreenMax = new Vector2(rectMin.X + MathF.Max(size.X, minimumWidth), rectMin.Y + size.Y);
                entry.HasOverlayBounds = true;

                if (hovered && entry.Tooltip is { } tooltip)
                {
                    using (ImRaii.Tooltip())
                    {
                        ImGuiHelpers.SeStringWrapped(tooltip.Encode(), drawParams);
                    }
                }

                if (hovered && entry.OnClick is { } onClick)
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

                    var clickType = ImGui.IsMouseClicked(ImGuiMouseButton.Left) ? MouseClickType.Left :
                                    ImGui.IsMouseClicked(ImGuiMouseButton.Right) ? MouseClickType.Right :
                                    (MouseClickType?)null;
                    if (clickType != null)
                    {
                        try
                        {
                            var io = ImGui.GetIO();
                            onClick(
                                new DtrInteractionEvent
                                {
                                    ClickType = clickType.Value,
                                    ModifierKeys = (io.KeyAlt ? ClickModifierKeys.Alt : 0) |
                                                   (io.KeyCtrl ? ClickModifierKeys.Ctrl : 0) |
                                                   (io.KeyShift ? ClickModifierKeys.Shift : 0),
                                    Position = ImGui.GetMousePos(),
                                });
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Error handling DTR bar overlay click for {what}", entry.Title);
                        }
                    }
                }
            }
        }
        finally
        {
            ImGui.End();
        }
    }

    private void PreFinalize(AddonEvent type, AddonArgs args)
    {
        this.dtrSnapshotVisible = false;
    }
}

/// <summary>
/// Plugin-scoped version of a AddonEventManager service.
/// </summary>
[PluginInterface]
[ServiceManager.ScopedService]
#pragma warning disable SA1015
[ResolveVia<IDtrBar>]
#pragma warning restore SA1015
internal sealed class DtrBarPluginScoped : IInternalDisposableService, IDtrBar
{
    private readonly LocalPlugin plugin;

    [ServiceManager.ServiceDependency]
    private readonly DtrBar dtrBarService = Service<DtrBar>.Get();

    [ServiceManager.ServiceConstructor]
    private DtrBarPluginScoped(LocalPlugin plugin) => this.plugin = plugin;

    /// <inheritdoc/>
    public IReadOnlyList<IReadOnlyDtrBarEntry> Entries => this.dtrBarService.Entries;

    /// <inheritdoc/>
    void IInternalDisposableService.DisposeService() => this.dtrBarService.Remove(this.plugin, null);

    /// <inheritdoc/>
    public IDtrBarEntry Get(string title, SeString? text = null) => this.dtrBarService.Get(this.plugin, title, text);

    /// <inheritdoc/>
    public void Remove(string title) => this.dtrBarService.Remove(this.plugin, title);
}
