using System;
using System.Collections.Generic;

namespace InfiniDesktop.Input
{
    [Flags]
    internal enum InputModifiers { None = 0, Ctrl = 1, Shift = 2, Alt = 4 }

    internal enum MouseButton { Left, Right }

    internal enum PointerTarget
    {
        Blank,
        Item,
        ZoneBody,    // edit mode: inside a zone (not on its chrome/edges)
        ZoneEdge,    // edit mode: on a zone edge/corner
        ZoneChrome,  // a zone's clickable chrome: chips/× (edit mode), collapse button or bundle (normal mode)
    }

    internal enum CanvasAction { None, Pan, RubberBandSelect, ItemPress, ZoneClick, CreateZone, MoveZone, ResizeZone }

    /// <summary>
    /// Design doc §11: gesture → action goes through one lookup, <c>GetActionForInput(button, modifiers, target)</c>,
    /// instead of being hardcoded, so the pan-vs-rubber-band ambiguity (§4) is a setting, not a rule. Zone-edit mode
    /// (§9) is a separate table because the same gesture means something else there.
    ///
    /// Only the shipped defaults exist for now (no settings UI yet). Ctrl is treated as a selection modifier
    /// ("add/toggle") layered on top of whatever the rest of the chord means, like Explorer, so it isn't part of the key.
    /// </summary>
    internal static class InputBindings
    {
        private static readonly Dictionary<(MouseButton, InputModifiers, PointerTarget), CanvasAction> Normal =
            new Dictionary<(MouseButton, InputModifiers, PointerTarget), CanvasAction>
            {
                // Blank canvas: plain drag pans (default per §4/§11); Shift+drag draws a selection rectangle.
                [(MouseButton.Left, InputModifiers.None, PointerTarget.Blank)] = CanvasAction.Pan,
                [(MouseButton.Left, InputModifiers.Shift, PointerTarget.Blank)] = CanvasAction.RubberBandSelect,
                // Items: press selects / starts an item drag, whatever the modifiers.
                [(MouseButton.Left, InputModifiers.None, PointerTarget.Item)] = CanvasAction.ItemPress,
                [(MouseButton.Left, InputModifiers.Shift, PointerTarget.Item)] = CanvasAction.ItemPress,
                // Zone chrome: the collapse button and collapsed bundles.
                [(MouseButton.Left, InputModifiers.None, PointerTarget.ZoneChrome)] = CanvasAction.ZoneClick,
                [(MouseButton.Left, InputModifiers.Shift, PointerTarget.ZoneChrome)] = CanvasAction.ZoneClick,
                // Backlog #21: a right-button drag on blank canvas draws a selection rectangle (a right-click without a drag
                // still opens the menu; anything else under a right drag falls back to that menu too).
                [(MouseButton.Right, InputModifiers.None, PointerTarget.Blank)] = CanvasAction.RubberBandSelect,
                [(MouseButton.Right, InputModifiers.Shift, PointerTarget.Blank)] = CanvasAction.RubberBandSelect,
            };

        private static readonly Dictionary<(MouseButton, InputModifiers, PointerTarget), CanvasAction> ZoneEdit =
            new Dictionary<(MouseButton, InputModifiers, PointerTarget), CanvasAction>
            {
                [(MouseButton.Left, InputModifiers.None, PointerTarget.Blank)] = CanvasAction.CreateZone,
                [(MouseButton.Left, InputModifiers.Shift, PointerTarget.Blank)] = CanvasAction.Pan,
                [(MouseButton.Left, InputModifiers.Shift, PointerTarget.ZoneBody)] = CanvasAction.Pan,
                [(MouseButton.Left, InputModifiers.None, PointerTarget.ZoneBody)] = CanvasAction.MoveZone,
                [(MouseButton.Left, InputModifiers.None, PointerTarget.ZoneEdge)] = CanvasAction.ResizeZone,
                [(MouseButton.Left, InputModifiers.None, PointerTarget.ZoneChrome)] = CanvasAction.ZoneClick,
            };

        public static CanvasAction GetActionForInput(MouseButton button, InputModifiers modifiers, PointerTarget target, bool zoneEditMode = false)
        {
            // Backlog #37 (Phase 22): Alt+drag draws a zone anywhere (on blank canvas or starting on an icon), without
            // zone-edit mode. Only Alt alone: Alt is otherwise ignored, like Ctrl.
            if (!zoneEditMode && button == MouseButton.Left && (modifiers & (InputModifiers.Alt | InputModifiers.Shift)) == InputModifiers.Alt
                && (target == PointerTarget.Blank || target == PointerTarget.Item)) return CanvasAction.CreateZone;
            var key = (button, modifiers & ~InputModifiers.Ctrl & ~InputModifiers.Alt, target);
            return (zoneEditMode ? ZoneEdit : Normal).TryGetValue(key, out var action) ? action : CanvasAction.None;
        }
    }
}
