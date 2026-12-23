// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>
    /// Keeps a window on its screen (laptops, 150 / 200 % scaling): never larger than the working area (screen without the
    /// task bar) and moved so that the title bar and the buttons at the bottom can be reached. All sizes in device
    /// independent pixels, positions in screen pixels. A window that sizes itself to its content needs a ScrollViewer
    /// around the part that may not fit.
    /// </summary>
    public static class ScreenFit
    {
        /// <summary>Title bar and borders, if the platform does not report them.</summary>
        private const double TitleBar = 32;

        /// <summary>Call in the constructor of the window.</summary>
        public static void Attach(Window window) => window.Opened += (s, e) => Apply(window);

        private static void Apply(Window window)
        {
            var screen = window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary;
            if (screen == null || window.WindowState != WindowState.Normal) return;
            var frame = window.FrameSize ?? window.ClientSize;
            var border = new Size(Math.Max(0, frame.Width - window.ClientSize.Width), Math.Max(TitleBar, frame.Height - window.ClientSize.Height));
            Limit(window, ClientArea(screen.WorkingArea, screen.Scaling, border));
            // move once the new size is in place
            Dispatcher.UIThread.Post(() =>
            {
                var size = window.ClientSize + border;
                var pos = Inside(screen.WorkingArea, PixelSize.FromSize(size, screen.Scaling), window.Position);
                if (pos != window.Position) window.Position = pos;
            }, DispatcherPriority.Background);
        }

        /// <summary>The largest client size that fits into a working area of <paramref name="area"/> screen pixels.</summary>
        public static Size ClientArea(PixelRect area, double scaling, Size border) =>
            new Size(Math.Max(0, area.Width / scaling - border.Width), Math.Max(0, area.Height / scaling - border.Height));

        /// <summary>Shrinks a window to <paramref name="max"/>; a resizable window can still be maximised afterwards.</summary>
        public static void Limit(Window window, Size max)
        {
            if (window.SizeToContent != SizeToContent.Manual || !window.CanResize)
            {
                window.MaxWidth = Math.Min(window.MaxWidth, max.Width);
                window.MaxHeight = Math.Min(window.MaxHeight, max.Height);
            }
            window.MinWidth = Math.Min(window.MinWidth, max.Width);
            window.MinHeight = Math.Min(window.MinHeight, max.Height);
            if (window.Width > max.Width) window.Width = max.Width;
            if (window.Height > max.Height) window.Height = max.Height;
        }

        /// <summary>The position next to <paramref name="pos"/> where a window of this size lies inside the area; top left wins.</summary>
        public static PixelPoint Inside(PixelRect area, PixelSize size, PixelPoint pos) =>
            new PixelPoint(Math.Max(area.X, Math.Min(pos.X, area.Right - size.Width)), Math.Max(area.Y, Math.Min(pos.Y, area.Bottom - size.Height)));
    }
}
