using HarmonyLib;
using UnityEngine;

namespace CircuitBuilderTools
{
    /// Shared state read by the patches below.
    public static class BuilderInput
    {
        public static float Zoom = 1f;

        /// While true the game sees no button presses, so the held item is not used by our own clicks.
        public static bool BlockGameButtons;

        /// While true a right click belongs to us from its very first frame. Everything else still reaches the game.
        public static bool OwnRightClick;

        public static bool Blocked
        {
            get { return BlockGameButtons || OwnRightClick && Input.GetMouseButton(1); }
        }

        public static bool CtrlHeld
        {
            get { return Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl); }
        }
    }

    // The game converts the mouse to a tile without considering camera zoom. Correct it here,
    // otherwise normal building would land on the wrong tile while zoomed.
    [HarmonyPatch(typeof(UIMouse), "GetMouseViewPosition")]
    public static class MouseZoomPatch
    {
        [HarmonyPostfix]
        public static void Postfix(Camera __0, ref Vector2 __result)
        {
            if (BuilderInput.Zoom != 1f && __0 == Manager.camera.gameCamera)
                __result *= BuilderInput.Zoom;
        }
    }

    [HarmonyPatch(typeof(PlayerInput), "IsButtonCurrentlyDown")]
    public static class ButtonHeldPatch
    {
        [HarmonyPostfix]
        public static void Postfix(ref bool __result)
        {
            if (BuilderInput.Blocked) __result = false;
        }
    }

    [HarmonyPatch(typeof(PlayerInput), "WasButtonPressedDownThisFrame")]
    public static class ButtonDownPatch
    {
        [HarmonyPostfix]
        public static void Postfix(ref bool __result)
        {
            if (BuilderInput.Blocked) __result = false;
        }
    }
}
