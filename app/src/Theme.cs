using System;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using Microsoft.Win32;

namespace Utter
{
    /// <summary>Light/dark palette following the Windows app theme, injected into XAML as resources.</summary>
    internal static class Theme
    {
        public static bool Dark
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        var v = k == null ? null : k.GetValue("AppsUseLightTheme");
                        return v is int && (int)v == 0;
                    }
                }
                catch { return false; }
            }
        }

        public static bool TaskbarDark
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    {
                        var v = k == null ? null : k.GetValue("SystemUsesLightTheme");
                        return !(v is int && (int)v == 1);
                    }
                }
                catch { return true; }
            }
        }

        /// <summary>Colour tokens. Names mirror the website so both feel like one product.</summary>
        public static string Resources(bool dark)
        {
            string[,] t = dark
                ? new[,] {
                    { "Bg", "#161616" }, { "Surface", "#1E1E1E" }, { "Raised", "#262626" }, { "Line", "#2E2E2E" }, { "LineStrong", "#3A3A3A" },
                    { "Ink", "#EDEDED" }, { "Muted", "#A1A1A1" }, { "Faint", "#707070" },
                    { "Solid", "#EDEDED" }, { "OnSolid", "#111111" }, { "Hover", "#232323" }, { "Accent", "#3B82F6" }, { "Danger", "#F87171" },
                    { "KeyTop", "#2A2A2A" }, { "KeySide", "#0E0E0E" } }
                : new[,] {
                    { "Bg", "#FFFFFF" }, { "Surface", "#FAFAFA" }, { "Raised", "#FFFFFF" }, { "Line", "#EBEBEB" }, { "LineStrong", "#D9D9D9" },
                    { "Ink", "#171717" }, { "Muted", "#666666" }, { "Faint", "#8F8F8F" },
                    { "Solid", "#171717" }, { "OnSolid", "#FFFFFF" }, { "Hover", "#F5F5F5" }, { "Accent", "#0A72EF" }, { "Danger", "#DC2626" },
                    { "KeyTop", "#FFFFFF" }, { "KeySide", "#DADADA" } };
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < t.GetLength(0); i++)
            {
                sb.AppendFormat("<Color x:Key=\"{0}C\">{1}</Color>", t[i, 0], t[i, 1]);
                sb.AppendFormat("<SolidColorBrush x:Key=\"{0}\" Color=\"{1}\"/>", t[i, 0], t[i, 1]);
            }
            return sb.ToString();
        }

        public const string Ns = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";

        /// <summary>Parses a XAML fragment. {RES} is replaced by the palette, {NS} by the namespaces.</summary>
        public static T Parse<T>(string xaml, bool dark) where T : class
        {
            xaml = xaml.Replace("{NS}", Ns).Replace("{RES}", Resources(dark));
            return (T)XamlReader.Parse(xaml);
        }
    }
}
