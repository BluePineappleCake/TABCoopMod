using System;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using TABCoopMod.Core;

namespace TABCoopMod.UI
{
    internal static class NativeHudButton
    {
        public static DXButton Create(DXObject parent, RectangleF area, string text, int z, Action onClick)
        {
            var button = GameBridge.CreateZXButtonSteam(text, DXKeys.None, smallFont: true);
            if (button == null)
                throw new InvalidOperationException("The native ZXButtonSteam control is unavailable.");

            button.Z = z;
            button.MouseClickInteractionEnabled = true;
            SetArea(button, area);
            button.Activated += _ =>
            {
                try { onClick?.Invoke(); }
                catch (Exception ex) { ModLogger.Warn($"[NativeHudButton] Click failed: {ex.Message}"); }
            };
            if (parent != null)
                parent.AddObject(button);
            return button;
        }

        public static void SetArea(DXButton button, RectangleF area)
        {
            if (button == null) return;
            button.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            button.State.Area = area;
            button.X = area.X;
            button.Y = area.Y;
            button.Width = area.Width;
            button.Height = area.Height;
        }

        public static void SetText(DXButton button, string text)
        {
            if (button != null)
                GameBridge.SetZXButtonSteamText(button, text);
        }

        public static void SetHue(DXButton button, int hueRotation)
        {
            if (button != null)
                GameBridge.SetZXButtonSteamHue(button, hueRotation);
        }

        public static void Remove(DXButton button)
        {
            if (button == null) return;
            try { button.RemoveFromParent(); }
            catch (Exception ex) { ModLogger.Warn($"[NativeHudButton] Remove failed: {ex.Message}"); }
        }
    }
}
