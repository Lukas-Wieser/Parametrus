// Copyright (c) 2026 Lukas Wieser
// SPDX-License-Identifier: MPL-2.0
//
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Parametrus.Editor.Avalonia
{
    /// <summary>
    /// Colours of the editor. The fixed colours of dark and light mode come from Themes/ParametrusTheme.axaml (Dark / Light
    /// dictionaries); custom mode computes canvas, node and derived colours. The brushes below are the ones the canvas
    /// draws with; <see cref="Attach"/> also puts them into Application.Resources under "Parametrus.&lt;Name&gt;", so XAML
    /// ({DynamicResource Parametrus.Panel}) and canvas always show the same colours, also right after a colour mode switch.
    /// </summary>
    internal static class EditorTheme
    {
        private static IResourceNode _theme;

        /// <summary>Brushes by resource key (without the "Parametrus." prefix).</summary>
        private static (string Key, SolidColorBrush Brush)[] All => new[]
        {
            ("Background", Background), ("GridMinor", GridMinor), ("GridMajor", GridMajor), ("NodeBody", NodeBody), ("NodeBorder", NodeBorder),
            ("Selected", Selected), ("Text", Text), ("TextDim", TextDim), ("BodyText", BodyText), ("BodyTextDim", BodyTextDim),
            ("PortIn", PortIn), ("PortOut", PortOut), ("PortMissing", PortMissing), ("Wire", Wire), ("WireActive", WireActive),
            ("Error", Error), ("Warning", Warning), ("Disabled", Disabled), ("WidgetBack", WidgetBack), ("WidgetFill", WidgetFill),
            ("Panel", Panel), ("TextBoxBack", TextBoxBack), ("Hover", Hover), ("RibbonBack", RibbonBack), ("SelectionBox", SelectionBox),
        };

        /// <summary>
        /// Uses <paramref name="theme"/> (ParametrusTheme.axaml) as source of the dark / light colours and publishes the brushes and
        /// ribbon sizes into the application resources. Called once at start-up (also by the designer and the UI tests).
        /// </summary>
        public static void Attach(Application app, IResourceNode theme)
        {
            _theme = theme;
            ApplyMode(ColorSettings.Mode, ColorSettings.UserCanvas, ColorSettings.UserNode, ColorSettings.UserRibbon);
            if (app == null) return;
            foreach (var (key, brush) in All) app.Resources["Parametrus." + key] = brush;
            PublishSizes(app);
            UiSettings.Changed -= OnSizes;
            UiSettings.Changed += OnSizes;
        }

        private static void OnSizes() => PublishSizes(Application.Current);

        /// <summary>Reads the theme colours again (after ParametrusTheme.axaml changed) and redraws all windows.</summary>
        public static void Reapply(IResourceNode theme)
        {
            Attach(Application.Current, theme);
            if (Application.Current?.ApplicationLifetime is global::Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d)
                foreach (var w in d.Windows)
                    foreach (var v in global::Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(w)) v.InvalidateVisual();
        }

        /// <summary>Ribbon sizes as resources (Parametrus.RibbonFontSize, …) for {DynamicResource} in XAML.</summary>
        public static void PublishSizes(Application app)
        {
            if (app == null) return;
            double font = UiSettings.RibbonFontSize, icon = UiSettings.RibbonIconSize;
            double button = Math.Ceiling(Math.Max(icon + 6, font * 1.8)), caption = Math.Max(8, font * 0.85), group = 3 * (button + 2);
            app.Resources["Parametrus.RibbonFontSize"] = font;
            app.Resources["Parametrus.RibbonIconSize"] = icon;
            app.Resources["Parametrus.RibbonButtonHeight"] = button;
            app.Resources["Parametrus.RibbonCaptionSize"] = caption;
            app.Resources["Parametrus.RibbonGroupHeight"] = group;
            app.Resources["Parametrus.RibbonScrollerHeight"] = group + caption * 1.5 + 10;
        }

        /// <summary>Colour of "Parametrus.&lt;key&gt;" in the dark or light dictionary of ParametrusTheme.axaml; <paramref name="fallback"/> without theme.</summary>
        private static Color ThemeColor(string key, bool light, string fallback)
        {
            if (_theme != null && _theme.TryGetResource("Parametrus." + key, light ? ThemeVariant.Light : ThemeVariant.Dark, out var v))
            {
                if (v is ISolidColorBrush b) return b.Color;
                if (v is Color c) return c;
            }
            return Color.Parse(fallback);
        }

        // Brushes are mutable: the colour mode (dark / light / custom) changes their colours at run time (UI thread).
        public static readonly SolidColorBrush Background = M("#1E1F22");
        public static readonly SolidColorBrush GridMinor = M("#2A2C31");
        public static readonly SolidColorBrush GridMajor = M("#383B41");
        public static readonly SolidColorBrush NodeBody = M("#2B2D31");
        public static readonly SolidColorBrush NodeBorder = M("#45484F");
        public static readonly SolidColorBrush Selected = M("#3D9BFF");
        public static readonly SolidColorBrush Text = M("#E6E6E6");
        public static readonly SolidColorBrush TextDim = M("#9AA0A6");
        /// <summary>Text on the node body (follows the node colour in custom mode).</summary>
        public static readonly SolidColorBrush BodyText = M("#E6E6E6");
        public static readonly SolidColorBrush BodyTextDim = M("#9AA0A6");
        public static readonly SolidColorBrush PortIn = M("#8AB4F8");
        public static readonly SolidColorBrush PortOut = M("#81C995");
        public static readonly SolidColorBrush PortMissing = M("#F28B82");
        public static readonly SolidColorBrush Wire = M("#9AA0A6");
        public static readonly SolidColorBrush WireActive = M("#3D9BFF");
        public static readonly SolidColorBrush Error = M("#E5534B");
        public static readonly SolidColorBrush Warning = M("#E3A008");
        public static readonly SolidColorBrush Disabled = M("#5F6368");
        public static readonly SolidColorBrush WidgetBack = M("#1A1B1E");
        public static readonly SolidColorBrush WidgetFill = M("#3D8BFD");
        public static readonly SolidColorBrush Panel = M("#25272B");
        /// <summary>Text area of Text Box nodes (dark: a bit lighter than the node body).</summary>
        public static readonly SolidColorBrush TextBoxBack = M("#36383D");
        public static readonly SolidColorBrush Hover = M("#3A4452");
        /// <summary>Background of the node buttons in the ribbon (own colour in custom mode, else the canvas colour).</summary>
        public static readonly SolidColorBrush RibbonBack = M("#1E1F22");
        public static readonly SolidColorBrush SelectionBox = M("#403D8BFD");

        /// <summary>True when the chrome is light (light mode, or custom mode with a light canvas).</summary>
        public static bool Light { get; private set; }
        public const string DarkCanvas = "#1E1F22", DarkNode = "#2B2D31", LightCanvas = "#DCE6F0", LightNode = "#F5F8FB", LightRibbon = "#E2E2E2";

        /// <summary>Colour mode: "dark", "light" or "user" (own canvas and node colours).</summary>
        public static void ApplyMode(string mode, string userCanvas = null, string userNode = null, string userRibbon = null)
        {
            Color canvas, node;
            if (mode == "user" && TryColor(userCanvas, out canvas) && TryColor(userNode, out node)) Light = Luma(canvas) > 0.55;
            else
            {
                Light = mode == "light";
                canvas = ThemeColor("Background", Light, Light ? LightCanvas : DarkCanvas);
                node = ThemeColor("NodeBody", Light, Light ? LightNode : DarkNode);
            }
            bool light = Light;
            void S(SolidColorBrush b, string dark, string lite) => b.Color = ThemeColor(KeyOf(b), light, light ? lite : dark);
            foreach (var b in new[] { Selected, PortIn, PortOut, PortMissing, WireActive, Error, Warning, WidgetFill, SelectionBox })
                b.Color = ThemeColor(KeyOf(b), light, b.Color.ToString());
            Background.Color = canvas;
            RibbonBack.Color = mode == "user" ? (TryColor(userRibbon, out var rb) ? rb : canvas)
                : ThemeColor("RibbonBack", Light, Light ? LightRibbon : DarkCanvas);
            GridMinor.Color = Mix(canvas, Light ? Colors.Black : Colors.White, 0.045);
            GridMajor.Color = Mix(canvas, Light ? Colors.Black : Colors.White, 0.11);
            NodeBody.Color = node;
            bool lightNode = Luma(node) > 0.55;
            BodyText.Color = Color.Parse(lightNode ? "#1B1D20" : "#E6E6E6");
            BodyTextDim.Color = Color.Parse(lightNode ? "#4A525C" : "#9AA0A6");
            S(NodeBorder, "#45484F", "#A4ACB5");
            S(Text, "#E6E6E6", "#1B1D20");
            S(TextDim, "#9AA0A6", "#59626C");
            S(Wire, "#9AA0A6", "#6E7984");
            S(Disabled, "#5F6368", "#B8BCC2");
            S(WidgetBack, "#1A1B1E", "#D5D9DE");
            S(Panel, "#25272B", "#EDEDED");
            TextBoxBack.Color = lightNode ? Color.Parse("#D5D9DE") : Mix(node, Colors.White, 0.07);
            S(Hover, "#3A4452", "#C9D6E6");
        }

        private static string KeyOf(SolidColorBrush b)
        {
            foreach (var (key, brush) in All) if (brush == b) return key;
            return "";
        }

        public static double Luma(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255;

        /// <summary>Readable text on a background colour.</summary>
        public static IBrush TextOn(IBrush bg) =>
            bg is ISolidColorBrush sc && Luma(sc.Color) > 0.55 ? B("#1B1D20") : B("#E6E6E6");

        public static bool TryColor(string hex, out Color c)
        {
            c = Colors.Black;
            return !string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex.Trim(), out c);
        }

        private static SolidColorBrush M(string hex) => new SolidColorBrush(Color.Parse(hex));

        public static IBrush Header(string category)
        {
            var dark = DarkHeader(category);
            return Light ? new SolidColorBrush(Mix(Color.Parse("#E2E6EB"), Accent(category), 0.30)) : B(dark);
        }

        private static string DarkHeader(string category)
        {
            switch (category ?? "")
            {
                case "Params": return "#4A5568";
                case "Math": return "#2F6F4E";
                case "Logic":
                case "Logic & Sets": return "#6B4F2A";
                case "Lists": return "#5B3E7A";
                case "Sets": return "#5B3E7A";
                case "Trees": return "#7A3E5B";
                case "Text": return "#3E5B7A";
                case "Geometry": return "#2E6A73";
            }
            if (category == "Model" || category.StartsWith("Tekla", StringComparison.Ordinal) || category.StartsWith("FreeCAD", StringComparison.Ordinal) || category.StartsWith("Blender", StringComparison.Ordinal) || category == "DetailCraft")
                return "#2E4F7A";
            return "#3C4043";
        }

        /// <summary>Category colour for the 3D preview (same as the WPF editor).</summary>
        public static Color Accent(string category)
        {
            switch (category ?? "")
            {
                case "Params": return Color.Parse("#3FB68B");
                case "Math": return Color.Parse("#5B8DEF");
                case "Logic":
                case "Logic & Sets": return Color.Parse("#B07CE8");
                case "Lists": return Color.Parse("#33B5C9");
                case "Sets": return Color.Parse("#E0A33B");
                case "Trees": return Color.Parse("#E5793B");
                case "Text": return Color.Parse("#D45D9A");
                case "Geometry": return Color.Parse("#8BC34A");
                case "Model":
                case "Tekla Model":
                case "FreeCAD":
                case "Blender":
                case "DetailCraft": return Color.Parse("#3D8BFD");
                case "Custom": return Color.Parse("#E8C547");
                case "Script": return Color.Parse("#4EC9B0");
                default: return Color.Parse("#8C99A6");
            }
        }

        /// <summary>Small symbol per category (ribbon tabs, fallback icon).</summary>
        public static string Glyph(string category)
        {
            switch (category ?? "")
            {
                case "Params": return "◆";
                case "Math": return "∑";
                case "Logic":
                case "Logic & Sets": return "≟";
                case "Lists": return "≡";
                case "Sets": return "∪";
                case "Trees": return "⌥";
                case "Text": return "T";
                case "Geometry": return "△";
                case "Model":
                case "Tekla Model":
                case "FreeCAD":
                case "Blender":
                case "DetailCraft": return "▣";
                case "Tekla Drawing": return "▤";
                case "Custom": return "★";
                case "Script": return "{}";
                default: return "●";
            }
        }

        /// <summary>Order of the ribbon tabs (same as the WPF editor).</summary>
        public static int CategoryOrder(string c)
        {
            switch (c)
            {
                case "Params": return 0;
                case "Math": return 1;
                case "Logic":
                case "Logic & Sets": return 2;
                case "Lists": return 3;
                case "Sets": return 4;
                case "Trees": return 5;
                case "Text": return 6;
                case "Geometry": return 7;
                case "Model":
                case "Tekla Model":
                case "FreeCAD":
                case "Blender":
                case "DetailCraft": return 8;
                case "Tekla Drawing": return 9;
                default: return 10;
            }
        }

        public static Color Mix(Color a, Color b, double t) =>
            Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

        public static IBrush B(string hex) => new SolidColorBrush(Color.Parse(hex));
    }

    /// <summary>
    /// Colour mode in Parametrus/user-settings.json (same keys as the WPF editor: ColorMode, UserCanvasColor, UserNodeColor).
    /// </summary>
    public static class ColorSettings
    {
        public static string Mode { get; private set; } = "dark";
        public static string UserCanvas { get; private set; } = "#2A3B4C";
        public static string UserNode { get; private set; } = EditorTheme.DarkNode;
        /// <summary>Ribbon background in custom mode; empty = canvas colour.</summary>
        public static string UserRibbon { get; private set; } = "";
        public static event Action Changed;

        private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Parametrus", "user-settings.json");

        public static void Load()
        {
            try
            {
                if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject j)
                {
                    if (j["ColorMode"] is JsonValue m && m.TryGetValue<string>(out var ms)) Mode = ms;
                    else if (j["LightMode"] is JsonValue lm && lm.TryGetValue<bool>(out var lb) && lb) Mode = "light";
                    if (j["UserCanvasColor"] is JsonValue c && c.TryGetValue<string>(out var cs)) UserCanvas = cs;
                    if (j["UserNodeColor"] is JsonValue n && n.TryGetValue<string>(out var ns)) UserNode = ns;
                    if (j["UserRibbonColor"] is JsonValue r && r.TryGetValue<string>(out var rs)) UserRibbon = rs;
                }
            }
            catch { }
            Apply();
        }

        /// <summary>Shows the colours right away without saving them (dialog open; Cancel restores with another preview).</summary>
        public static void Preview(string mode, string canvas, string node, string ribbon)
        {
            Mode = mode; UserCanvas = canvas; UserNode = node; UserRibbon = ribbon;
            Apply();
            Changed?.Invoke();
        }

        public static void Set(string mode, string canvas = null, string node = null, string ribbon = null)
        {
            Mode = mode;
            if (canvas != null) UserCanvas = canvas;
            if (node != null) UserNode = node;
            if (ribbon != null) UserRibbon = ribbon;
            Apply();
            try
            {
                var j = (File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null) ?? new JsonObject();
                j["ColorMode"] = Mode; j["UserCanvasColor"] = UserCanvas; j["UserNodeColor"] = UserNode; j["UserRibbonColor"] = UserRibbon;
                j.Remove("LightMode");
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
            Changed?.Invoke();
        }

        private static void Apply()
        {
            EditorTheme.ApplyMode(Mode, UserCanvas, UserNode, UserRibbon);
            if (Application.Current != null) Application.Current.RequestedThemeVariant = EditorTheme.Light ? ThemeVariant.Light : ThemeVariant.Dark;
        }
    }

    /// <summary>Sizes of the editor UI in Parametrus/user-settings.json: NodeScale (node size, 1 = 100 %), RibbonFontSize, RibbonIconSize.</summary>
    public static class UiSettings
    {
        public const double DefaultNodeScale = 1.15, DefaultRibbonFont = 12.5, DefaultRibbonIcon = 18, DefaultHeaderFont = 12, DefaultHeaderIcon = 16;
        /// <summary>Node header title (pt) and icon (px) before NodeScale.</summary>
        public static double HeaderFontSize { get; private set; } = DefaultHeaderFont;
        public static double HeaderIconSize { get; private set; } = DefaultHeaderIcon;
        public static double NodeScale { get; private set; } = DefaultNodeScale;
        /// <summary>Canvas zoom factor per mouse wheel notch ("ZoomStep" in user-settings.json, 1.05 – 2).</summary>
        public static double ZoomStep { get; private set; } = 1.3;
        public static double RibbonFontSize { get; private set; } = DefaultRibbonFont;
        public static double RibbonIconSize { get; private set; } = DefaultRibbonIcon;
        /// <summary>Node look: Classic (default), Flat, Soft, Outline.</summary>
        public static string NodeStyle { get; private set; } = "Classic";
        public static readonly string[] NodeStyles = { "Classic", "Flat", "Soft", "Outline" };

        public static void SetNodeStyle(string style)
        {
            if (Array.IndexOf(NodeStyles, style) < 0) style = "Classic";
            NodeStyle = style;
            try
            {
                var j = (File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null) ?? new JsonObject();
                j["NodeStyle"] = style;
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
            Changed?.Invoke();
        }
        public static event Action Changed;

        private static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Parametrus", "user-settings.json");

        static UiSettings()
        {
            try
            {
                if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject j)
                {
                    if (j["NodeStyle"] is JsonValue sv && sv.TryGetValue<string>(out var st) && Array.IndexOf(NodeStyles, st) >= 0) NodeStyle = st;
                    NodeScale = Read(j, "NodeScale", NodeScale, 0.6, 2.5);
                    ZoomStep = Read(j, "ZoomStep", ZoomStep, 1.05, 2);
                    RibbonFontSize = Read(j, "RibbonFontSize", RibbonFontSize, 8, 24);
                    RibbonIconSize = Read(j, "RibbonIconSize", RibbonIconSize, 10, 48);
                    HeaderFontSize = Read(j, "HeaderFontSize", HeaderFontSize, 8, 24);
                    HeaderIconSize = Read(j, "HeaderIconSize", HeaderIconSize, 10, 40);
                }
            }
            catch { }
        }

        private static double Read(JsonObject j, string key, double def, double min, double max) =>
            j[key] is JsonValue v && v.TryGetValue<double>(out var d) && d >= min && d <= max ? d : def;

        /// <summary>Applies sizes right away without saving them (dialog open; Cancel restores with another preview).</summary>
        public static void Preview(double nodeScale, double ribbonFont, double ribbonIcon, double headerFont, double headerIcon) =>
            Set(nodeScale, ribbonFont, ribbonIcon, headerFont, headerIcon, false);

        public static void Set(double nodeScale, double ribbonFont, double ribbonIcon, double headerFont, double headerIcon) =>
            Set(nodeScale, ribbonFont, ribbonIcon, headerFont, headerIcon, true);

        private static void Set(double nodeScale, double ribbonFont, double ribbonIcon, double headerFont, double headerIcon, bool save)
        {
            HeaderFontSize = Math.Max(8, Math.Min(24, headerFont));
            HeaderIconSize = Math.Max(10, Math.Min(40, headerIcon));
            NodeScale = Math.Max(0.6, Math.Min(2.5, nodeScale));
            RibbonFontSize = Math.Max(8, Math.Min(24, ribbonFont));
            RibbonIconSize = Math.Max(10, Math.Min(48, ribbonIcon));
            if (save) try
            {
                var j = (File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null) ?? new JsonObject();
                j["NodeScale"] = NodeScale; j["RibbonFontSize"] = RibbonFontSize; j["RibbonIconSize"] = RibbonIconSize;
                j["HeaderFontSize"] = HeaderFontSize; j["HeaderIconSize"] = HeaderIconSize;
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                File.WriteAllText(FilePath, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
            Changed?.Invoke();
        }
    }
}
