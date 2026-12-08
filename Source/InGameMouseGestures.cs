using System;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using RimBridgeServer.Sdk;
using UnityEngine;

namespace RimBridgeInGameMouse;

public sealed partial class InGameMouse
{
    [Tool("rimbridge_ingame_mouse/drag",
        Description = "Prefer this tool for dragging sliders, scrollbars, or other controls inside RimWorld. Moves to the start, presses the selected button, moves to the destination while held, and releases it in one call. Use fresh rimworld/get_ui_layout target IDs or full-client screenshot points.",
        ResultDescription = "Returns success after sending mouse-up at the destination. Inspect the UI to confirm the control responded.")]
    public static async Task<object> Drag(IRimBridgeContext context, CancellationToken cancellationToken,
        [ToolParameter(Description = "Start X in full-client coordinates. Pass both fromX and fromY, or use fromTargetId.")] float? fromX = null,
        [ToolParameter(Description = "Start Y from the top of the RimWorld client.")] float? fromY = null,
        [ToolParameter(Description = "End X in full-client coordinates. Pass both toX and toY, or use toTargetId.")] float? toX = null,
        [ToolParameter(Description = "End Y from the top of the RimWorld client.")] float? toY = null,
        [ToolParameter(Description = "Button to drag with: left, right, or middle.")] string button = "left",
        [ToolParameter(Description = "Duration of the held movement in milliseconds, from 150 to 3000.")] int travelMs = 413,
        [ToolParameter(Description = "Optional fresh UI element or surface ID whose center is the start point.")] string? fromTargetId = null,
        [ToolParameter(Description = "Optional fresh UI element or surface ID whose center is the destination.")] string? toTargetId = null)
    {
        int index = ButtonIndex(button);
        if (index < 0 || !IsTravelValid(travelMs))
            return new { success = false, message = "Use left, right, or middle and a travel duration of 150 to 3000 ms." };

        await InputGate.WaitAsync(cancellationToken);
        bool started = false;
        bool completed = false;
        try
        {
            if (HasHeldButton())
                return new { success = false, message = "Release the current button with mouse_up before starting a drag." };

            var from = await ResolvePoint(context, fromX, fromY, fromTargetId, cancellationToken);
            var to = await ResolvePoint(context, toX, toY, toTargetId, cancellationToken);
            if (from == to)
                return new { success = false, message = "Choose different starting and ending points." };

            started = true;
            await Move(from.x, from.y, travelMs, cancellationToken);
            await SendButton(index, true, cancellationToken);
            await Move(to.x, to.y, travelMs, cancellationToken);
            await SendButton(index, false, cancellationToken);
            completed = true;
            return new { success = true, holdActive = true, button, fromX = from.x, fromY = from.y, toX = to.x, toY = to.y };
        }
        catch (ArgumentException ex)
        {
            return new { success = false, message = ex.Message };
        }
        finally
        {
            if (started && !completed)
                Release();
            InputGate.Release();
        }
    }

    [Tool("rimbridge_ingame_mouse/scroll",
        Description = "Scroll a list or panel inside RimWorld directly. Use a fresh rimworld/get_ui_layout capture and pass the scroll_view element's target ID. The visible cursor moves to that view before scrolling.",
        ResultDescription = "Returns the RimBridge scroll result with before and after positions and whether the view actually moved.")]
    public static async Task<object> Scroll(IRimBridgeContext context, CancellationToken cancellationToken,
        [ToolParameter(Description = "Fresh ui-element: ID whose kind is scroll_view in rimworld/get_ui_layout.")] string targetId,
        [ToolParameter(Description = "Vertical scroll delta in UI pixels. Positive moves down.")] float deltaY = 0,
        [ToolParameter(Description = "Horizontal scroll delta in UI pixels. Positive moves right.")] float deltaX = 0,
        [ToolParameter(Description = "Cursor travel duration in milliseconds, from 150 to 3000.")] int travelMs = 413)
    {
        if (targetId?.StartsWith("ui-element:", StringComparison.Ordinal) != true ||
            !float.IsFinite(deltaX) || !float.IsFinite(deltaY) ||
            (Math.Abs(deltaX) < 0.001f && Math.Abs(deltaY) < 0.001f) || !IsTravelValid(travelMs))
            return new { success = false, message = "Pass a fresh scroll_view target, a nonzero finite scroll delta, and a valid travel duration." };

        await InputGate.WaitAsync(cancellationToken);
        bool started = false;
        bool completed = false;
        try
        {
            if (HasHeldButton())
                return new { success = false, message = "Release the current button with mouse_up before scrolling." };

            var point = await ResolvePoint(context, null, null, targetId, cancellationToken);
            started = true;
            await Move(point.x, point.y, travelMs, cancellationToken);
            var result = await context.Tools.CallAsync("rimworld/scroll_ui_target",
                new { targetId, deltaY, deltaX }, cancellationToken: cancellationToken);
            completed = result.Succeeded() && result.PayloadSuccess() == true;
            return new { success = completed, holdActive = completed, result.Error, result.Result };
        }
        catch (ArgumentException ex)
        {
            return new { success = false, message = ex.Message };
        }
        finally
        {
            if (started && !completed)
                Release();
            InputGate.Release();
        }
    }

    private static Task<Vector2> ResolvePoint(IRimBridgeContext context, float? x, float? y,
        string? targetId, CancellationToken cancellationToken)
    {
        if (x.HasValue || y.HasValue)
        {
            if (x is float px && y is float py && IsPointValid(px, py))
                return Task.FromResult(new Vector2(px, py));
            throw new ArgumentException("Pass both x and y as finite, nonnegative coordinates.");
        }

        if (targetId == null ||
            (!targetId.StartsWith("ui-element:", StringComparison.Ordinal) &&
             !targetId.StartsWith("ui-surface:", StringComparison.Ordinal)))
            throw new ArgumentException("Pass both coordinates or a fresh ui-element: or ui-surface: target ID.");

        return context.MainThread.InvokeAsync(() => ResolveLayoutCenter(targetId), cancellationToken);
    }

    private static Vector2 ResolveLayoutCenter(string targetId)
    {
        // Reuse the host's read-only lookup of the captured layout. The SDK has no bounds lookup for a target ID.
        var workbench = AccessTools.TypeByName("RimBridgeServer.RimBridgeUiWorkbench");
        var locate = workbench == null ? null : AccessTools.Method(workbench, "TryResolveClipArea");
        if (locate == null)
            throw new ArgumentException("This RimBridgeServer version does not expose UI target bounds. Pass x and y instead.");

        object?[] args = [targetId, null, null];
        if (locate.Invoke(null, args) is not true || args[1] == null)
            throw new ArgumentException(args[2] is string { Length: > 0 } error
                ? error : "UI target is unavailable. Capture a fresh layout or pass x and y.");

        object area = args[1]!;
        var rect = AccessTools.Property(area.GetType(), "Rect")?.GetValue(area);
        if (rect == null ||
            ReadCoordinate(rect, "X") is not float x || ReadCoordinate(rect, "Y") is not float y ||
            ReadCoordinate(rect, "Width") is not float width || ReadCoordinate(rect, "Height") is not float height ||
            width <= 0 || height <= 0 || !IsPointValid(x + width / 2, y + height / 2))
            throw new ArgumentException("The UI target has no usable bounds. Capture a fresh layout or pass x and y.");

        return new Vector2(x + width / 2, y + height / 2);
    }

    private static float? ReadCoordinate(object rect, string name) =>
        AccessTools.Property(rect.GetType(), name)?.GetValue(rect) as float?;
}
