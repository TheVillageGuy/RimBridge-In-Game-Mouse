using System;
using HarmonyLib;
using UnityEngine;

namespace RimBridgeInGameMouse;

public sealed partial class InGameMouse
{
    [ThreadStatic] private static bool inGuiPass;
    private static int bridgeClickButton = -1;
    private static bool bridgeClickHeld;

    private static void InstallButtonState(Harmony harmony, Type dispatch)
    {
        harmony.Patch(RequireMethod(dispatch, "Dispatch"),
            prefix: Patch(nameof(BeginGuiPass)), finalizer: Patch(nameof(EndGuiPass)));
        harmony.Patch(RequireMethod(typeof(Input), nameof(Input.GetMouseButton)),
            prefix: Patch(nameof(ReadButtonHeld)));
        harmony.Patch(RequireMethod(typeof(Input), nameof(Input.GetMouseButtonDown)),
            prefix: Patch(nameof(ReadButtonDown)));
        harmony.Patch(RequireMethod(typeof(Input), nameof(Input.GetMouseButtonUp)),
            prefix: Patch(nameof(ReadButtonUp)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(Input), nameof(Input.mousePosition)),
            prefix: Patch(nameof(ReadMousePosition)));
    }

    private static void BeginGuiPass(out bool __state)
    {
        __state = inGuiPass;
        inGuiPass = true;
    }

    private static void EndGuiPass(bool __state) => inGuiPass = __state;

    private static bool ReadButtonHeld(int __0, ref bool __result) =>
        ReadSyntheticButton(__0, null, ref __result);

    private static bool ReadButtonDown(int __0, ref bool __result) =>
        ReadSyntheticButton(__0, EventType.MouseDown, ref __result);

    private static bool ReadButtonUp(int __0, ref bool __result) =>
        ReadSyntheticButton(__0, EventType.MouseUp, ref __result);

    private static bool ReadSyntheticButton(int button, EventType? edge, ref bool result)
    {
        if (!inGuiPass)
            return true;

        lock (Sync)
        {
            if (!IsHolding() && heldButton < 0 && !injectingButton && bridgeClickButton < 0)
                return true;

            var current = Event.current;
            bool nativeEvent = injectingButton && current != null;
            bool bridgeEvent = bridgeClickButton >= 0 && current?.button == bridgeClickButton;
            bool down = (nativeEvent || bridgeEvent) && current?.rawType == EventType.MouseDown;
            bool up = (nativeEvent || bridgeEvent) && current?.rawType == EventType.MouseUp;

            if (bridgeEvent)
            {
                if (down)
                    bridgeClickHeld = true;
                else if (up)
                    bridgeClickHeld = false;
            }

            // Some RimWorld widgets poll Input even during an explicitly dispatched GUI event.
            // Report the same button state as the event and keep it across redraws.
            if (edge.HasValue)
            {
                result = current?.button == button && (edge == EventType.MouseDown ? down : up);
                return false;
            }

            result = current?.button == button && down ||
                !(current?.button == button && up) &&
                (heldButton == button || (bridgeClickHeld && bridgeClickButton == button));
            return false;
        }
    }

    private static bool ReadMousePosition(ref Vector3 __result)
    {
        if (!inGuiPass)
            return true;

        lock (Sync)
        {
            if (!hasPosition || (!IsHolding() && heldButton < 0 && !injectingButton && bridgeClickButton < 0))
                return true;

            __result = new Vector3(lastPosition.x, Screen.height - 1f - lastPosition.y, 0);
            return false;
        }
    }
}
