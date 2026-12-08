using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using RimBridgeServer.Sdk;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimBridgeInGameMouse;

public sealed class InGameMouse
{
    private static readonly object Sync = new();
    private static readonly SemaphoreSlim InputGate = new(1, 1);
    private static readonly GUI.WindowFunction CursorWindow = DrawCursorContents;
    private const int CursorWindowId = 2000000002;

    private static bool installed;
    private static Motion? motion;
    private static MenuClick? menuClick;
    private static Vector2 lastPosition;
    private static bool hasPosition;
    private static Texture2D? cursorTexture;

    private sealed class Motion(float x, float y, int travelMs, Vector2? origin)
    {
        public readonly Vector2 Target = new(x, y);
        public readonly long Start = Stopwatch.GetTimestamp();
        public readonly int TravelMs = travelMs;
        public readonly TaskCompletionSource RenderedAtTarget = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Vector2? Origin = origin;
        public bool Arrived;
        public long Expires = Stopwatch.GetTimestamp() + 60 * Stopwatch.Frequency;
    }

    private sealed class MenuClick(Vector2 position)
    {
        public readonly Vector2 Position = position;
        public readonly TaskCompletionSource<bool> Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Matched;
    }

    [Tool("rimbridge_ingame_mouse/click",
        Description = "Prefer this tool over Windows Computer Use for mouse clicks inside RimWorld, including ordinary left clicks and right-click context menus. First use rimworld/get_ui_layout or a fresh full-client rimworld/take_screenshot to locate the target. For a context menu, use button=right, inspect the resulting layout or screenshot, then click the menu on its own surface. The Windows pointer stays in place. Use rimbridge_ingame_mouse/release when handing back control.",
        ResultDescription = "Returns success, holdActive, and click or text-entry details. A successful click does not verify the resulting UI state.")]
    public static async Task<object> Click(IRimBridgeContext context, CancellationToken cancellationToken,
        [ToolParameter(Description = "UI surface ID from a fresh layout, such as ui-surface:…, or main-menu for a left click on RimWorld's title menu.")] string targetId,
        [ToolParameter(Description = "Horizontal pixel coordinate from the left edge of the full RimWorld client.")] float x,
        [ToolParameter(Description = "Vertical pixel coordinate from the top edge of the full RimWorld client.")] float y,
        [ToolParameter(Description = "Mouse button: left, right, or middle. Use right to open a context menu where supported.")] string button = "left",
        [ToolParameter(Description = "Cursor travel duration in milliseconds, from 150 to 3000.")] int travelMs = 413,
        [ToolParameter(Description = "Pause after the cursor arrives and before clicking, from 100 to 2000 milliseconds.")] int pauseMs = 250,
        [ToolParameter(Description = "Optional text to set after a left click on a supported field outside the title menu. Requires textTargetId.")] string? text = null,
        [ToolParameter(Description = "Fresh ui-element: ID of the editable text field. Use with text.")] string? textTargetId = null)
    {
        if (string.IsNullOrWhiteSpace(targetId) || !IsPointValid(x, y, travelMs) ||
            button is not ("left" or "right" or "middle") || pauseMs is < 100 or > 2000 ||
            (targetId == "main-menu" && button != "left") ||
            (text != null && (button != "left" || targetId == "main-menu" ||
                textTargetId?.StartsWith("ui-element:", StringComparison.Ordinal) != true)))
            return new { success = false, message = "A valid surface, point, button, timing and text target are required." };

        await InputGate.WaitAsync(cancellationToken);
        var succeeded = false;
        try
        {
            var current = await Move(x, y, travelMs, cancellationToken);
            await Task.Delay(pauseMs, cancellationToken);
            lock (Sync)
            {
                if (motion != current)
                    return new { success = false, message = "The mouse was released before the click." };
            }

            if (targetId == "main-menu")
            {
                var request = new MenuClick(new Vector2(x, y));
                lock (Sync)
                    menuClick = request;
                try
                {
                    succeeded = await request.Completed.Task.WaitAsync(TimeSpan.FromSeconds(7), cancellationToken);
                    return new { success = succeeded, holdActive = succeeded,
                        message = succeeded ? "Activated the main-menu button." : "No drawn main-menu button matched that point." };
                }
                finally
                {
                    lock (Sync)
                        menuClick = null;
                }
            }

            var click = await context.Tools.CallAsync("rimworld/click_ui_point",
                new { targetId, x, y, button }, cancellationToken: cancellationToken);
            succeeded = click.Succeeded();
            if (text == null || !succeeded)
                return new { success = succeeded, holdActive = succeeded, click.Error, click.Result };

            var typing = await context.Tools.CallAsync("rimworld/set_text_field",
                new { targetId = textTargetId, text, mode = "instant" }, cancellationToken: cancellationToken);
            succeeded = typing.Succeeded();
            return new { success = succeeded, holdActive = succeeded, click = click.Result, typing.Error, typing.Result };
        }
        finally
        {
            if (!succeeded)
                Release();
            InputGate.Release();
        }
    }

    [Tool("rimbridge_ingame_mouse/hover",
        Description = "Prefer this tool over Windows Computer Use to move or hover the mouse inside RimWorld without clicking. Use a fresh layout or full-client screenshot to choose a point, then inspect the UI or take another screenshot to see a tooltip or hover state. Use rimbridge_ingame_mouse/release when handing back control.",
        ResultDescription = "Returns success, holdActive, and the destination in RimWorld client pixels.")]
    public static async Task<object> Hover(CancellationToken cancellationToken,
        [ToolParameter(Description = "Horizontal pixel coordinate from the left edge of the full RimWorld client.")] float x,
        [ToolParameter(Description = "Vertical pixel coordinate from the top edge of the full RimWorld client.")] float y,
        [ToolParameter(Description = "Cursor travel duration in milliseconds, from 150 to 3000.")] int travelMs = 413)
    {
        if (!IsPointValid(x, y, travelMs))
            return new { success = false, message = "A valid screen point and travel duration are required." };
        await InputGate.WaitAsync(cancellationToken);
        try
        {
            await Move(x, y, travelMs, cancellationToken);
            return new { success = true, holdActive = true, x, y };
        }
        catch
        {
            Release();
            throw;
        }
        finally
        {
            InputGate.Release();
        }
    }

    [Tool("rimbridge_ingame_mouse/release",
        Description = "Hand control back to the player. Cancels pending cursor movement or a pending title-menu click and restores physical mouse input inside RimWorld immediately. The hold also expires automatically after 60 seconds.",
        ResultDescription = "Returns success after releasing the hold. Safe to call when there is no active hold.")]
    public static object Release()
    {
        lock (Sync)
        {
            motion?.RenderedAtTarget.TrySetCanceled();
            menuClick?.Completed.TrySetCanceled();
            motion = null;
        }
        return new { success = true };
    }

    [Tool("rimbridge_ingame_mouse/status",
        Description = "Check whether the in-game mouse hold is active before handing control back to the player, or inspect the last in-game cursor position.",
        ResultDescription = "Returns active, hasPosition, x, and y. Coordinates are full-client RimWorld pixels and are meaningful when hasPosition is true.")]
    public static object Status()
    {
        lock (Sync)
            return new { success = true, active = IsHolding(), hasPosition, x = lastPosition.x, y = lastPosition.y };
    }

    private static bool IsPointValid(float x, float y, int travelMs) =>
        float.IsFinite(x) && float.IsFinite(y) && x >= 0 && y >= 0 && travelMs is >= 150 and <= 3000;

    private static bool IsHolding() => motion != null && Stopwatch.GetTimestamp() < motion.Expires;

    private static async Task<Motion> Move(float x, float y, int travelMs, CancellationToken cancellationToken)
    {
        Install();
        Motion current;
        lock (Sync)
        {
            current = new Motion(x, y, travelMs, hasPosition ? lastPosition : null);
            motion = current;
        }
        await current.RenderedAtTarget.Task.WaitAsync(TimeSpan.FromSeconds(7), cancellationToken);
        return current;
    }

    private static void Install()
    {
        lock (Sync)
        {
            if (installed)
                return;
            var dispatch = AccessTools.TypeByName("RimWorldWaylith.Imgui.ImguiDispatch")
                ?? throw new InvalidOperationException("The Waylith input dispatcher is unavailable.");
            var harmony = new Harmony("local.rimbridge.ingame-mouse");
            try
            {
                harmony.Patch(RequireMethod(dispatch, "ReadPhysMouse"), postfix: Patch(nameof(HoldPosition)));
                harmony.Patch(RequireMethod(dispatch, "RunInputPass"), prefix: Patch(nameof(AllowPhysicalMouse)));
                harmony.Patch(RequireMethod(dispatch, "RunScrollPass"), prefix: Patch(nameof(AllowPhysicalMouse)));
                harmony.Patch(RequireMethod(typeof(WindowStack), "WindowStackOnGUI"), postfix: Patch(nameof(DrawCursor)));
                harmony.Patch(RequireMethod(typeof(MainMenuDrawer), "MainMenuOnGUI"),
                    prefix: Patch(nameof(BeginMenuDraw)), finalizer: Patch(nameof(EndMenuDraw)));
                var guiButton = AccessTools.Method(typeof(GUI), "Button", [typeof(Rect), typeof(string), typeof(GUIStyle)])
                    ?? throw new MissingMethodException(typeof(GUI).FullName, "Button");
                harmony.Patch(guiButton, prefix: Patch(nameof(ActivateMenuButton)));
                installed = true;
            }
            catch
            {
                harmony.UnpatchAll(harmony.Id);
                throw;
            }
        }
    }

    private static MethodInfo RequireMethod(Type type, string name) =>
        AccessTools.Method(type, name) ?? throw new MissingMethodException(type.FullName, name);

    private static HarmonyMethod Patch(string name) =>
        new(RequireMethod(typeof(InGameMouse), name));

    private static void HoldPosition(ref Vector2 __result)
    {
        lock (Sync)
        {
            if (motion is { } current && IsHolding())
            {
                var target = new Vector2(current.Target.x * Screen.width / UI.screenWidth,
                    current.Target.y * Screen.height / UI.screenHeight);
                current.Origin ??= __result;
                var elapsed = Stopwatch.GetElapsedTime(current.Start).TotalMilliseconds;
                var progress = (float)Math.Clamp(elapsed / current.TravelMs, 0, 1);
                var eased = progress * progress * (3 - 2 * progress);
                __result = Vector2.Lerp(current.Origin.Value, target, eased);
                current.Arrived = progress >= 1;
            }
            else
            {
                motion = null;
            }
            lastPosition = __result;
            hasPosition = true;
        }
    }

    private static bool AllowPhysicalMouse()
    {
        lock (Sync)
            return !IsHolding();
    }

    private static void DrawCursor()
    {
        if (Event.current == null)
            return;
        Vector2 position;
        lock (Sync)
        {
            if (!IsHolding() || !hasPosition)
                return;
            position = lastPosition;
        }

        var scaleX = (float)UI.screenWidth / Screen.width;
        var scaleY = (float)UI.screenHeight / Screen.height;
        var texture = cursorTexture ??= (Texture2D?)AccessTools.Field(typeof(CustomCursor), "CursorTex").GetValue(null);
        if (texture == null)
            return;
        var rect = new Rect(position.x * scaleX - 3, position.y * scaleY - 3, texture.width, texture.height);
        GUI.Window(CursorWindowId, rect, CursorWindow, string.Empty, GUIStyle.none);
        GUI.BringWindowToFront(CursorWindowId);
    }

    private static void DrawCursorContents(int id)
    {
        if (Event.current?.type != EventType.Repaint || cursorTexture is not { } texture)
            return;
        GUI.DrawTexture(new Rect(0, 0, texture.width, texture.height), texture);
        lock (Sync)
        {
            if (motion is { Arrived: true } current && IsHolding())
                current.RenderedAtTarget.TrySetResult();
        }
    }

    [ThreadStatic] private static MenuClick? drawingMenuClick;

    private static void BeginMenuDraw()
    {
        lock (Sync)
            drawingMenuClick = Event.current?.type == EventType.Repaint && IsHolding() ? menuClick : null;
    }

    private static void EndMenuDraw()
    {
        var request = drawingMenuClick;
        drawingMenuClick = null;
        request?.Completed.TrySetResult(request.Matched);
    }

    private static bool ActivateMenuButton(Rect __0, ref bool __result)
    {
        if (drawingMenuClick is not { Matched: false } request ||
            !__0.Contains(request.Position - GUIUtility.GUIToScreenPoint(Vector2.zero)))
            return true;
        request.Matched = true;
        __result = true;
        return false;
    }
}

