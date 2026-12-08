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

public sealed partial class InGameMouse
{
    private static readonly object Sync = new();
    private static readonly SemaphoreSlim InputGate = new(1, 1);

    private static bool installed;
    private static Motion? motion;
    private static MenuClick? menuClick;
    private static Vector2 lastPosition;
    private static bool hasPosition;
    private static Texture2D? cursorTexture;
    private static MethodInfo? runInputPass;
    private static int heldButton = -1;
    private static Vector2 lastDragPoint;
    private static ButtonRequest? buttonRequest;
    [ThreadStatic] private static bool injectingButton;

    private sealed record ButtonRequest(int Button, bool Down)
    {
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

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
        Description = "Prefer this tool over Windows Computer Use for mouse clicks inside RimWorld, including ordinary left clicks and right-click context menus. Pass a fresh UI element target ID from rimworld/get_ui_layout to click its center, or use a surface ID with explicit coordinates from a full-client screenshot. For a context menu, use button=right, inspect the resulting layout or screenshot, then click the menu on its own surface. The Windows pointer stays in place. Use rimbridge_ingame_mouse/release when handing back control.",
        ResultDescription = "Returns success, holdActive, and click or text-entry details. A successful click does not verify the resulting UI state.")]
    public static async Task<object> Click(IRimBridgeContext context, CancellationToken cancellationToken,
        [ToolParameter(Description = "Fresh ui-element: or ui-surface: ID, or main-menu with explicit coordinates for a left click on the title menu.")] string targetId,
        [ToolParameter(Description = "Horizontal coordinate from the client left edge. Omit both coordinates to use the target center.")] float? x = null,
        [ToolParameter(Description = "Vertical coordinate from the client top edge. Required with x.")] float? y = null,
        [ToolParameter(Description = "Mouse button: left, right, or middle. Use right to open a context menu where supported.")] string button = "left",
        [ToolParameter(Description = "Cursor travel duration in milliseconds, from 150 to 3000.")] int travelMs = 413,
        [ToolParameter(Description = "Pause after the cursor arrives and before clicking, from 100 to 2000 milliseconds.")] int pauseMs = 250,
        [ToolParameter(Description = "Optional text to set after a left click on a supported field outside the title menu. Requires textTargetId.")] string? text = null,
        [ToolParameter(Description = "Fresh ui-element: ID of the editable text field. Use with text.")] string? textTargetId = null)
    {
        if (string.IsNullOrWhiteSpace(targetId) || !IsTravelValid(travelMs) ||
            ButtonIndex(button) < 0 || pauseMs is < 100 or > 2000 ||
            (targetId == "main-menu" && button != "left") ||
            (text != null && (button != "left" || targetId == "main-menu" ||
                textTargetId?.StartsWith("ui-element:", StringComparison.Ordinal) != true)))
            return new { success = false, message = "A valid surface, point, button, timing and text target are required." };

        await InputGate.WaitAsync(cancellationToken);
        bool started = false;
        bool succeeded = false;
        try
        {
            if (HasHeldButton())
                return new { success = false, message = "Use mouse_up before clicking." };

            var point = await ResolvePoint(context, x, y, targetId, cancellationToken);
            started = true;
            var current = await Move(point.x, point.y, travelMs, cancellationToken);
            await Task.Delay(pauseMs, cancellationToken);
            lock (Sync)
            {
                if (motion != current)
                    return new { success = false, message = "The mouse was released before the click." };
            }

            if (targetId == "main-menu")
            {
                var request = new MenuClick(point);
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

            RimBridgeToolCallResult<object> click;
            lock (Sync)
                bridgeClickButton = ButtonIndex(button);
            try
            {
                click = await context.Tools.CallAsync("rimworld/click_ui_point",
                    new { targetId, x = point.x, y = point.y, button }, cancellationToken: cancellationToken);
            }
            finally
            {
                lock (Sync)
                {
                    bridgeClickButton = -1;
                    bridgeClickHeld = false;
                }
            }
            succeeded = click.Succeeded();
            if (text == null || !succeeded)
                return new { success = succeeded, holdActive = succeeded, click.Error, click.Result };

            var typing = await context.Tools.CallAsync("rimworld/set_text_field",
                new { targetId = textTargetId, text, mode = "instant" }, cancellationToken: cancellationToken);
            succeeded = typing.Succeeded();
            return new { success = succeeded, holdActive = succeeded, click = click.Result, typing.Error, typing.Result };
        }
        catch (ArgumentException ex)
        {
            return new { success = false, message = ex.Message };
        }
        finally
        {
            if (started && !succeeded)
                Release();
            InputGate.Release();
        }
    }

    [Tool("rimbridge_ingame_mouse/hover",
        Description = "Prefer this tool over Windows Computer Use to move or hover the mouse inside RimWorld without clicking. Pass a fresh UI target ID or full-client coordinates. If a button is held, this sends drag events as the cursor moves. For an ordinary drag, prefer the single-call rimbridge_ingame_mouse/drag tool. Use rimbridge_ingame_mouse/release when handing back control.",
        ResultDescription = "Returns success, holdActive, and the destination in RimWorld client pixels.")]
    public static async Task<object> Hover(IRimBridgeContext context, CancellationToken cancellationToken,
        [ToolParameter(Description = "Horizontal coordinate from the client left edge. Omit both coordinates to use the target center.")] float? x = null,
        [ToolParameter(Description = "Vertical coordinate from the client top edge. Required with x.")] float? y = null,
        [ToolParameter(Description = "Cursor travel duration in milliseconds, from 150 to 3000.")] int travelMs = 413,
        [ToolParameter(Description = "Fresh UI element or surface ID. Omit x and y to move to its center.")] string? targetId = null)
    {
        if (!IsTravelValid(travelMs))
            return new { success = false, message = "Cursor travel must take 150 to 3000 ms." };
        await InputGate.WaitAsync(cancellationToken);
        try
        {
            var point = await ResolvePoint(context, x, y, targetId, cancellationToken);
            await Move(point.x, point.y, travelMs, cancellationToken);
            return new { success = true, holdActive = true, x = point.x, y = point.y };
        }
        catch (ArgumentException ex)
        {
            return new { success = false, message = ex.Message };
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

    [Tool("rimbridge_ingame_mouse/mouse_down",
        Description = "Press and hold a mouse button at the current in-game cursor position. First position the cursor with hover. To drag a slider, scrollbar, or other in-game control, call mouse_down, hover at the destination, then mouse_up with the same button. Use these tools for dragging inside RimWorld without moving the Windows pointer.")]
    public static Task<object> MouseDown(CancellationToken cancellationToken,
        [ToolParameter(Description = "Mouse button to hold: left, right, or middle.")] string button = "left") =>
        SetButton(button, true, cancellationToken);

    [Tool("rimbridge_ingame_mouse/mouse_up",
        Description = "Release the held in-game mouse button at the current position. Use after moving the cursor with hover during a drag.")]
    public static Task<object> MouseUp(CancellationToken cancellationToken,
        [ToolParameter(Description = "Mouse button to release: left, right, or middle. Match the button used by mouse_down.")] string button = "left") =>
        SetButton(button, false, cancellationToken);

    private static async Task<object> SetButton(string button, bool down, CancellationToken cancellationToken)
    {
        int index = ButtonIndex(button);
        if (index < 0)
            return new { success = false, message = "Use left, right, or middle." };

        await InputGate.WaitAsync(cancellationToken);
        try
        {
            lock (Sync)
            {
                if (down && (!IsHolding() || heldButton >= 0))
                    return new { success = false, message = "Position the cursor with hover and release any held button first." };
                if (!down && heldButton != index)
                    return new { success = false, message = "That button is not held." };

            }
            await SendButton(index, down, cancellationToken);
            return new { success = true, button, held = down };
        }
        catch (ArgumentException ex)
        {
            return new { success = false, message = ex.Message };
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

    private static async Task SendButton(int index, bool down, CancellationToken cancellationToken)
    {
        var request = new ButtonRequest(index, down);
        lock (Sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsHolding() || (down ? heldButton >= 0 : heldButton != index))
                throw new InvalidOperationException("The cursor or button hold was released before the input could be sent.");
            buttonRequest = request;
        }
        await request.Completed.Task.WaitAsync(TimeSpan.FromSeconds(7), cancellationToken);
    }

    private static int ButtonIndex(string button) => button switch
    {
        "left" => 0,
        "right" => 1,
        "middle" => 2,
        _ => -1
    };

    private static bool HasHeldButton()
    {
        lock (Sync)
            return heldButton >= 0;
    }

    private static void DispatchButtonAndDrag(object __instance, Vector2 __0, EventModifiers __1)
    {
        lock (Sync)
        {
            if (buttonRequest is { Down: true } pending && !IsHolding())
            {
                buttonRequest = null;
                pending.Completed.TrySetCanceled();
            }

            var request = buttonRequest;
            int button = request?.Button ?? heldButton;
            if (button < 0)
                return;

            bool release = !IsHolding() || request is { Down: false };
            if (request == null && !release && __0 == lastDragPoint)
                return;

            var type = release ? EventType.MouseUp : request != null ? EventType.MouseDown : EventType.MouseDrag;
            injectingButton = true;
            try
            {
                if (release && request != null && __0 != lastDragPoint)
                    runInputPass!.Invoke(__instance, [EventType.MouseDrag, button, __0, __1]);
                runInputPass!.Invoke(__instance, [type, button, __0, __1]);
                if (release && button == 0)
                    GUIUtility.hotControl = 0;

                heldButton = release ? -1 : button;
                lastDragPoint = __0;
                buttonRequest = null;
                request?.Completed.TrySetResult();
            }
            finally
            {
                injectingButton = false;
            }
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
            buttonRequest?.Completed.TrySetCanceled();
            buttonRequest = null;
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
            return new { success = true, active = IsHolding(), heldButton, hasPosition, x = lastPosition.x, y = lastPosition.y };
    }

    private static bool IsPointValid(float x, float y) =>
        float.IsFinite(x) && float.IsFinite(y) && x >= 0 && y >= 0;

    private static bool IsTravelValid(int travelMs) => travelMs is >= 150 and <= 3000;

    private static bool IsHolding() => motion != null && Stopwatch.GetTimestamp() < motion.Expires;

    private static async Task<Motion> Move(float x, float y, int travelMs, CancellationToken cancellationToken)
    {
        Install();
        Motion current;
        lock (Sync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (heldButton >= 0 && !IsHolding())
                throw new InvalidOperationException("Wait for the previous button to be released before moving again.");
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
                InstallButtonState(harmony, dispatch);
                harmony.Patch(RequireMethod(dispatch, "ReadPhysMouse"), postfix: Patch(nameof(HoldPosition)));
                runInputPass = RequireMethod(dispatch, "RunInputPass");
                harmony.Patch(runInputPass, prefix: Patch(nameof(AllowPhysicalMouse)));
                harmony.Patch(RequireMethod(dispatch, "DispatchKeyboard"), prefix: Patch(nameof(DispatchButtonAndDrag)));
                harmony.Patch(RequireMethod(dispatch, "RunScrollPass"), prefix: Patch(nameof(AllowPhysicalMouse)));
                harmony.Patch(RequireMethod(typeof(GUI), "ProcessPendingWindows"), postfix: Patch(nameof(DrawCursor)));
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
                if (heldButton >= 0)
                    __result = lastDragPoint;
            }
            lastPosition = __result;
            hasPosition = true;
        }
    }

    private static bool AllowPhysicalMouse()
    {
        lock (Sync)
            return injectingButton || (!IsHolding() && heldButton < 0);
    }

    private static void DrawCursor()
    {
        if (Event.current?.type != EventType.Repaint)
            return;

        lock (Sync)
        {
            if (!IsHolding() || !hasPosition)
                return;

            var texture = cursorTexture ??= (Texture2D?)AccessTools.Field(typeof(CustomCursor), "CursorTex").GetValue(null);
            if (texture == null)
                return;

            // Draw after the actual windows. A cursor window would receive pointer hit tests.
            var matrix = GUI.matrix;
            GUI.matrix = Matrix4x4.identity;
            try
            {
                GUI.DrawTexture(new Rect(lastPosition.x - 3, lastPosition.y - 3, texture.width, texture.height), texture);
            }
            finally
            {
                GUI.matrix = matrix;
            }

            if (motion is { Arrived: true } current)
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

