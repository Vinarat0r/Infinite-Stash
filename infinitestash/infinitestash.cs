using System.Reflection;
using System.Text.Json;
using EFT.UI.DragAndDrop;
using EFT.Communications;
using SPTushonka.Common.Http;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using EFT.InventoryLogic;
using EFT.UI;
using SPTushonka.Reflection.Patching;
using UnityEngine;
using UnityEngine.UI;
using Grid = EFT.InventoryLogic.Grid;

namespace InfiniteStashClient;

[BepInPlugin("com.vinarator.infinitestash", "Vinarator-InfiniteStash", "1.1.0")]
[BepInDependency("com.sptushonka.core")]
public sealed class Plugin : BasePlugin
{
    internal static ConfigEntry<bool> Smart = null!;
    internal static BepInEx.Logging.ManualLogSource Logger = null!;

    public override void Load()
    {
        Logger = Log;
        var rows = Config.Bind("Stash", "Rows", 10000, new ConfigDescription(
            "Total stash rows. Set to 1 for one extra row above the base capacity. Shrinking moves items up if needed. If they do not fit, the stash keeps its previous size. Open your stash and click Apply size.",
            new AcceptableValueRange<int>(1, 10000)));
        Smart = Config.Bind("Stash", "Smart scroll", true,
            "Limit the scrollbar to the last occupied rows. The mouse wheel always scrolls through the entire stash.");
        Config.Bind("Stash", "Apply", false, new ConfigDescription("Apply the selected size to the open stash.", null,
            new ConfigurationManagerAttributes { CustomDrawer = _ =>
            {
                if (!GUILayout.Button("Apply size", Array.Empty<GUILayoutOption>())) return;
                try
                {
                    Config.Save();
                    ScrollBoundsPatch.Apply(rows);
                }
                catch (Exception ex)
                {
                    Log.LogError(ex);
                    NotificationManager.DisplayMessageNotification("Could not resize the stash. Check the InfiniteStash log.");
                }
            }}));
        new StashPanelPatch().Enable();
        new HandlePatch().Enable();
        new ScrollBoundsPatch().Enable();
        new ScrollbarUpdatePatch().Enable();
        new StashClosePatch().Enable();
        new HandleVisualsPatch().Enable();
        new StashBonusPatch().Enable();
    }
}

internal sealed class ConfigurationManagerAttributes
{
    public required Action<ConfigEntryBase> CustomDrawer;
}

public sealed class StashPanelPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(SimpleStashPanel).GetMethod(nameof(SimpleStashPanel.Show), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!;

    [PatchPostfix]
    public static void Postfix(SimpleStashPanel __instance)
    {
        var grids = __instance._item?.Grids;
        ScrollBoundsPatch.Track(__instance, grids is { Length: > 0 } ? grids[0] : null);
    }
}

public sealed class StashBonusPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(Stash).GetMethod(nameof(Stash.UpdateBonuses))!;

    [PatchPostfix]
    public static void Postfix(Stash __instance)
    {
        var grid = __instance.Grid;
        if (grid != null) ScrollBoundsPatch.RestoreHeight(grid);
    }
}

public sealed class StashClosePatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(SimpleStashPanel).GetMethod(nameof(SimpleStashPanel.Close),
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;

    [PatchPrefix]
    public static void Prefix(SimpleStashPanel __instance) => ScrollBoundsPatch.Release(__instance);
}

public sealed class HandlePatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(ScrollRect).GetMethod("SetNormalizedPosition",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

    [PatchPrefix]
    public static void Prefix(ScrollRect __instance, ref float __0, int __1)
    {
        if (__1 == 1) ScrollBoundsPatch.MapHandle(__instance, ref __0);
    }
}

public sealed class ScrollbarUpdatePatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() => typeof(ScrollRect).GetMethod("UpdateScrollbars",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

    [PatchPrefix]
    public static bool Prefix(ScrollRect __instance)
        => !ScrollBoundsPatch.UpdateBar(__instance, true);
}

public sealed class HandleVisualsPatch : ModulePatch
{
    internal static readonly Dictionary<IntPtr, float> Sizes = new();

    protected override MethodBase GetTargetMethod() => typeof(Scrollbar).GetMethod("UpdateVisuals",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

    [PatchPrefix]
    public static void Prefix(Scrollbar __instance)
    {
        if (Sizes.TryGetValue(__instance.Pointer, out float size) && Math.Abs(__instance.m_Size - size) > 0.000001f)
            __instance.m_Size = size;
    }
}

internal readonly record struct ScrollRange(float Travel, float Ratio, float Size)
{
    internal static ScrollRange Calculate(float full, float viewport, int height, int bottom, bool smart)
    {
        if (height <= 0 || full <= viewport || viewport <= 0) return new(0, 1, 1);
        float range = full - viewport;
        float cell = full / height;
        if (!smart) return new(range, 1f, Math.Max(0.08f, viewport / full));
        float travel = Math.Min(range, Math.Max(1, bottom - 3) * cell);
        return new(travel, travel / range, Math.Max(0.10f, viewport / (viewport + travel)));
    }

    internal static ScrollRange FromGrid(float content, float viewport, float cell, int height, int bottom, bool smart)
    {
        if (cell <= 0 || height <= 0) return Calculate(content, viewport, height, bottom, smart);
        float expected = cell * height;
        if (Math.Abs(content - expected) > Math.Max(cell, expected * 0.02f)) content = expected;
        return Calculate(content, viewport, height, bottom, smart);
    }

    internal (float Start, float End) Anchors(float value, bool reverse)
    {
        float start = (reverse ? 1f - value : value) * (1f - Size);
        return (start, Math.Min(1f, start + Size));
    }

    internal float Thumb(float offset) => Travel > 0 ? Math.Clamp(1f - offset / Travel, 0f, 1f) : 1f;
    internal float Position(float thumb) => 1f - (1f - Math.Clamp(thumb, 0f, 1f)) * Ratio;
}

public sealed class ScrollBoundsPatch : ModulePatch
{
    private static readonly Dictionary<IntPtr, State> Active = new();
    private static bool subscribed;
    private static string? appliedId;
    private static string? appliedTemplate;
    private static int appliedHeight;

    internal static void RestoreHeight(Grid grid)
    {
        var item = grid.ParentItem;
        if (grid.ID != "hideout" || item?.Template?.Parent?.StringId != "566abbb64bdc2d144c8b457d") return;
        var templates = item.Template.TryCast<CompoundItemTemplate>()?.Grids;
        if (templates is not { Length: > 0 }) return;
        int height = appliedId == item.Id && appliedTemplate == item.StringTemplateId
            ? appliedHeight : templates[0].GridHeight;
        if (height <= 0 || height >= grid.GridHeight || grid.GridWidth != templates[0].GridWidth) return;
        var collection = grid.ItemCollection;
        if (collection?.ItemsList is not { } items) return;
        for (int i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            var pos = collection.GetLocation(entry);
            if (pos == null || pos.y + entry.CalculateRotatedSize(pos.r).Y > height) return;
        }
        State.ResizeGrid(grid, height);
        grid.RevalidateSpaceBuffer();
        grid.RaiseResizeEvent();
    }

    internal static void Release(SimpleStashPanel panel)
    {
        foreach (var pair in Active.ToArray())
        {
            if (pair.Value.Scroll && pair.Value.Panel && pair.Value.Panel.Pointer != panel.Pointer) continue;
            Active.Remove(pair.Key);
            pair.Value.Restore();
        }
    }

    internal static void Track(SimpleStashPanel panel, Grid? grid)
    {
        Release(panel);
        var scroll = panel._stashScroll;
        var magnifier = panel._simplePanel?._viewMagnifier;
        if (magnifier != null && magnifier && magnifier._scrollRect && magnifier._scrollRect.verticalScrollbar)
            scroll = magnifier._scrollRect;
        if (!scroll) return;
        if (Active.Remove(scroll.Pointer, out var old)) old.Restore();
        if (grid?.ID != "hideout" || grid.GridWidth <= 0 || grid.ParentItem?.Template?.Parent?.StringId != "566abbb64bdc2d144c8b457d") return;
        RestoreHeight(grid);
        Active[scroll.Pointer] = new State(scroll, grid, panel);
        if (subscribed) return;
        Canvas.willRenderCanvases += BeforeRender;
        subscribed = true;
    }

    internal static void Apply(ConfigEntry<int> rows)
    {
        var state = Active.Values.FirstOrDefault(s => s.Scroll && s.Scroll.isActiveAndEnabled &&
            s.Panel && s.Panel.isActiveAndEnabled && s.Panel._item?.Id == s.Grid.ParentItem.Id);
        if (state == null) NotificationManager.DisplayMessageNotification("Open your character stash and click Apply size.");
        else state.BeginRefresh(rows);
    }

    internal static void BeforeRender()
    {
        foreach (var state in Active.Values)
            if (state.Scroll && state.Scroll.isActiveAndEnabled)
                state.TryDraw(false);
    }

    internal static void MapHandle(ScrollRect scroll, ref float value)
    {
        if (!Active.TryGetValue(scroll.Pointer, out var state) || !Plugin.Smart.Value || state.Range.Ratio >= 1f) return;
        var bar = scroll.verticalScrollbar;
        if (bar && Math.Abs(bar.value - value) < 0.000001f && value != scroll.verticalNormalizedPosition)
            value = state.Range.Position(value);
    }

    private sealed class State(ScrollRect scroll, Grid grid, SimpleStashPanel panel)
    {
        internal readonly ScrollRect Scroll = scroll;
        internal readonly Grid Grid = grid;
        internal readonly SimpleStashPanel Panel = panel;
        internal ScrollRange Range = new(0, 1, 1);
        private IntPtr trackedBar;
        private RectTransform? savedHandle;
        private RectTransform? savedGraphic;
        private Vector2 handleOffsets;
        private Vector2 graphicOffsets;
        private Vector2 graphicAnchors;
        private bool drawing;
        private int failedFrame = -1000;
        private int version = -1;
        private int count = -1;
        private int rows = 1;
        private float nextScan;
        private bool wasSmart;
        private ConfigEntry<int>? pending;
        private Il2CppSystem.Threading.Tasks.Task<Comfort.Common.IResult>? flush;
        private float deadline;
        private int pendingRows;

        internal void BeginRefresh(ConfigEntry<int> setting)
        {
            if (pending != null) return;
            var session = Panel._itemUiContext?.ClientSession;
            flush = session?.FlushOperationQueue();
            pendingRows = setting.Value;
            deadline = Time.unscaledTime + 12f;
            pending = setting;
        }

        internal void FinishRefresh()
        {
            if (pending == null) return;
            try
            {
                if (flush != null && !flush.IsCompleted && Time.unscaledTime < deadline) return;
                var setting = pending;
                pending = null;
                if (flush != null && (!flush.IsCompleted || flush.IsFaulted || flush.IsCanceled ||
                    flush.Result?.Failed == true))
                {
                    NotificationManager.DisplayMessageNotification("Pending inventory changes could not be saved. Stash size unchanged.");
                    return;
                }
                if (setting.Value != pendingRows || !Panel || !Panel.isActiveAndEnabled || Panel._item?.Id != Grid.ParentItem.Id)
                {
                    NotificationManager.DisplayMessageNotification("Stash or size changed. Click Apply size again.");
                    return;
                }
                NotificationManager.DisplayMessageNotification(Refresh(setting));
            }
            catch (Exception ex)
            {
                pending = null;
                Plugin.Logger.LogError(ex);
                NotificationManager.DisplayMessageNotification("Could not refresh the stash. Check the InfiniteStash log.");
            }
            finally { if (pending == null) flush = null; }
        }

        internal static void ResizeGrid(Grid target, int height)
        {
            if (target.GridHeight == height) return;
            target.ClampSize(target.GridWidth, height, true);
            if (target.GridHeight == height) return;
            var empty = new Grid(target.ID, target.GridWidth, height, target.CanStretchVertically,
                target.CanStretchHorizontally, target.Filters, target.ParentItem, 0);
            target.GridHeight = height;
            target.LayoutBuffer = empty.LayoutBuffer;
            target.Horizontal = empty.Horizontal;
            target.Vertical = empty.Vertical;
            var collection = target.ItemCollection;
            if (collection == null) return;
            var list = collection.ItemsList;
            for (int i = 0; i < list.Count; i++)
                target.SetLayout(list[i], collection.GetLocation(list[i]), true, false);
        }

        internal string Refresh(ConfigEntry<int> setting)
        {
            var collection = Grid.ItemCollection;
            var list = collection.ItemsList;
            var cells = new Dictionary<string, int[]>();
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                var pos = collection.GetLocation(item);
                cells.Add(item.Id, [pos.x, pos.y, (int)pos.r]);
            }
            var request = JsonSerializer.Serialize(new { Stash = Grid.ParentItem.Id, Rows = setting.Value, Items = cells });
            using var doc = JsonDocument.Parse(RequestHandler.PostJson("/infinitestash/resize", request));
            var reply = doc.RootElement;
            if (reply.TryGetProperty("error", out var error))
            {
                Plugin.Logger.LogWarning(error.GetString());
                return error.GetString() ?? "Stash size unchanged.";
            }
            if (!reply.TryGetProperty("height", out var h)) return "Update the InfiniteStash server mod and restart the server.";
            int height = h.GetInt32();
            setting.Value = reply.GetProperty("rows").GetInt32();
            if (height <= 0) return "Could not fit all items. The stash size has not changed.";
            var positions = reply.GetProperty("items");
            var moves = new List<(Item item, LocationInGrid pos, int x, int y)>();
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                var pos = collection.GetLocation(item);
                var cell = positions.GetProperty(item.Id);
                int x = cell[0].GetInt32(), y = cell[1].GetInt32();
                if (pos.x != x || pos.y != y) moves.Add((item, pos, x, y));
            }
            var view = Panel._simplePanel?._viewMagnifier?._gridView;
            foreach (var m in moves) Grid.SetLayout(m.item, m.pos, false, false);
            foreach (var m in moves)
            {
                (m.pos.x, m.pos.y) = (m.x, m.y);
                Grid.SetLayout(m.item, m.pos, true, false);
            }
            appliedId = Grid.ParentItem.Id;
            appliedTemplate = Grid.ParentItem.StringTemplateId;
            appliedHeight = height;
            ResizeGrid(Grid, height);
            Grid.RevalidateSpaceBuffer();
            Grid.RaiseResizeEvent();
            var template = Grid.ParentItem.Template.TryCast<CompoundItemTemplate>()?.Grids;
            if (template is { Length: > 0 } && template[0].Pointer != Grid.Pointer)
                ResizeGrid(template[0], height);
            Scroll.StopMovement();
            Scroll.verticalNormalizedPosition = 1f;
            if (view != null && view)
            {
                foreach (var m in moves)
                    if (view.ItemViews.TryGetValue(m.item.Id, out var icon) && icon) view.SetItemViewPosition(icon, m.pos);
                view.MagnifyIfPossible();
            }
            count = -1;
            Canvas.ForceUpdateCanvases();
            Scroll.UpdateBounds();
            return $"Stash resized to {height} rows. Moved {moves.Count} items.";
        }

        private static Vector2 Offsets(RectTransform rect) => new(rect.sizeDelta.y, rect.anchoredPosition.y);

        private static void SetOffsets(RectTransform rect, Vector2 offsets)
        {
            var size = rect.sizeDelta;
            if (Math.Abs(size.y - offsets.x) > 0.001f) rect.sizeDelta = new Vector2(size.x, offsets.x);
            var pos = rect.anchoredPosition;
            if (Math.Abs(pos.y - offsets.y) > 0.001f) rect.anchoredPosition = new Vector2(pos.x, offsets.y);
        }

        private static void Stretch(RectTransform rect, float start, float end)
        {
            var min = rect.anchorMin;
            var max = rect.anchorMax;
            if (Math.Abs(min.y - start) > 0.000001f) rect.anchorMin = new Vector2(min.x, start);
            if (Math.Abs(max.y - end) > 0.000001f) rect.anchorMax = new Vector2(max.x, end);
        }

        internal void Restore()
        {
            HandleVisualsPatch.Sizes.Remove(trackedBar);
            trackedBar = IntPtr.Zero;
            if (savedGraphic != null && savedGraphic)
            {
                Stretch(savedGraphic, graphicAnchors.x, graphicAnchors.y);
                SetOffsets(savedGraphic, graphicOffsets);
            }
            if (savedHandle != null && savedHandle)
            {
                SetOffsets(savedHandle, handleOffsets);
                if (Scroll && Scroll.verticalScrollbar && Scroll.m_ContentBounds.size.y > 0f)
                {
                    var bar = Scroll.verticalScrollbar;
                    bar.size = Math.Clamp(Scroll.m_ViewBounds.size.y / Scroll.m_ContentBounds.size.y, 0f, 1f);
                    bar.SetValueWithoutNotify(Scroll.verticalNormalizedPosition);
                }
            }
            savedGraphic = null;
            savedHandle = null;
            wasSmart = false;
            Range = new(0, 1, 1);
        }

        private void LayoutHandle(Scrollbar bar, RectTransform handle, float thumb)
        {
            if (savedHandle == null || !savedHandle || savedHandle.Pointer != handle.Pointer)
            {
                savedGraphic = null;
                savedHandle = handle;
                handleOffsets = Offsets(handle);
                var graphic = bar.targetGraphic ? bar.targetGraphic.rectTransform : null;
                if (graphic != null && graphic && graphic.parent is { } parent && parent && parent.Pointer == handle.Pointer)
                {
                    savedGraphic = graphic;
                    graphicOffsets = Offsets(graphic);
                    graphicAnchors = new Vector2(graphic.anchorMin.y, graphic.anchorMax.y);
                }
            }
            var (start, end) = Range.Anchors(thumb, bar.reverseValue);
            Stretch(handle, start, end);
            SetOffsets(handle, Vector2.zero);
            if (savedGraphic != null && savedGraphic)
            {
                Stretch(savedGraphic, 0f, 1f);
                SetOffsets(savedGraphic, Vector2.zero);
            }
        }

        private bool Draw(bool nativeUpdate)
        {
            var bar = Scroll.verticalScrollbar;
            if (!bar || !Panel || !Panel.isActiveAndEnabled) return false;
            bool smart = Plugin.Smart.Value;
            if (nativeUpdate && Scroll.horizontal && Scroll.horizontalScrollbar) return false;
            float full = Scroll.m_ContentBounds.size.y;
            float viewport = Scroll.viewRect.rect.height;
            if (viewport <= 0 || Grid.GridHeight <= 0) return false;
            if (smart)
            {
                var collection = Grid.ItemCollection;
                int n = collection.Count;
                int current = collection.Items._version;
                float now = Time.unscaledTime;
                if (!wasSmart || n != count || current != version || now >= nextScan)
                {
                    var items = collection.ItemsList;
                    int bottom = 1;
                    for (int i = 0; i < n; i++)
                    {
                        var item = items[i];
                        var pos = collection.GetLocation(item);
                        if (pos == null) return false;
                        bottom = Math.Max(bottom, pos.y + Math.Max(1, item.CalculateRotatedSize(pos.r).Y));
                    }
                    rows = bottom;
                    version = current;
                    count = n;
                    nextScan = now + (n < 2000 ? 0.25f : 1f);
                }
            }
            Range = ScrollRange.FromGrid(full, viewport, GridView.CELL_SIZE, Grid.GridHeight, rows, smart);
            float offset = Scroll.m_ContentBounds.max.y - Scroll.m_ViewBounds.max.y;
            float thumb = Range.Thumb(offset);
            if (trackedBar != bar.Pointer)
            {
                HandleVisualsPatch.Sizes.Remove(trackedBar);
                trackedBar = bar.Pointer;
            }
            HandleVisualsPatch.Sizes[trackedBar] = Range.Size;
            if (Math.Abs(bar.size - Range.Size) > 0.000001f) bar.size = Range.Size;
            if (Math.Abs(bar.value - thumb) > 0.000001f) bar.SetValueWithoutNotify(thumb);
            var handle = bar.handleRect;
            if (handle) LayoutHandle(bar, handle, thumb);
            wasSmart = smart;
            return true;
        }

        internal bool TryDraw(bool nativeUpdate)
        {
            if (drawing || Time.frameCount - failedFrame < 120) return false;
            drawing = true;
            try { return Draw(nativeUpdate); }
            catch (Exception ex)
            {
                Restore();
                failedFrame = Time.frameCount;
                Plugin.Logger.LogWarning($"Using standard scrolling until the stash refreshes: {ex.Message}");
                return false;
            }
            finally { drawing = false; }
        }
    }

    internal static bool UpdateBar(ScrollRect scroll, bool nativeUpdate)
        => Active.TryGetValue(scroll.Pointer, out var state) && state.TryDraw(nativeUpdate);

    protected override MethodBase GetTargetMethod() => typeof(ScrollRect).GetMethod("LateUpdate",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;

    [PatchPostfix]
    public static void Postfix(ScrollRect __instance)
    {
        if (!Active.TryGetValue(__instance.Pointer, out var state)) return;
        state.FinishRefresh();
        state.TryDraw(false);
    }
}
