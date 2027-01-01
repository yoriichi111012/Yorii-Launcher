using Microsoft.UI.Windowing;
using System;
using Windows.Graphics;

namespace Yorii_Launcher.Helpers;

internal static class WindowSizeHelper
{
    public static void ResizeProportional(AppWindow appWindow, int baseWidth, int baseHeight)
    {
        var area = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
        int width = Math.Min((int)Math.Round(area.OuterBounds.Width * baseWidth / 1920.0), area.WorkArea.Width);
        int height = Math.Min((int)Math.Round(area.OuterBounds.Height * baseHeight / 1080.0), area.WorkArea.Height);
        appWindow.Resize(new SizeInt32(width, height));
    }
}
