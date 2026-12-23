using System;
using System.Linq;

namespace testing_in_app.Configuration
{
    public sealed record HardcodedChromeApp(string Name, string Url, string IconGlyph);

    /// <summary>
    /// ============================================================================
    /// HARDCODED CHROME URLS CONFIGURATION (Custom Apps Tab)
    /// ============================================================================
    /// Only URLs listed in <see cref="AllowedApps"/> below can be opened inside
    /// the "Custom Apps" Chrome tab of this WinUI application.
    /// Free-form URL entry is intentionally disabled.
    ///
    /// HOW TO CHANGE OR ADD URLS:
    ///   1. Edit the <c>Url</c> property of any entry below (e.g., change Gmail's URL).
    ///   2. Or add another <c>new HardcodedChromeApp("Title", "https://...", "\uE715")</c> entry.
    ///   3. Rebuild and run the app — the Custom Apps Chrome tab will load the first
    ///      URL automatically and only allow opening URLs defined in this list.
    ///
    /// OPTIONAL CHROME MODE:
    ///   - <c>UseAppMode = true</c> (default): launches Chrome in app-window mode so
    ///     the Chrome address bar is hidden and users cannot type other URLs.
    ///   - <c>UseAppMode = false</c>: launches Chrome with a standard Chrome tab strip.
    /// ============================================================================
    /// </summary>
    public static class CustomAppsConfig
    {
        public const bool UseAppMode = true;

        public static readonly HardcodedChromeApp[] AllowedApps =
        [
            // Default hardcoded URL opened inside the embedded Chrome tab:
            new HardcodedChromeApp(
                Name: "Gmail",
                Url: "https://mail.google.com",
                IconGlyph: "\uE715"),

            // To allow additional hardcoded URLs in the Chrome tab, uncomment or add entries here:
            // new HardcodedChromeApp(
            //     Name: "Google Calendar",
            //     Url: "https://calendar.google.com",
            //     IconGlyph: "\uE787"),
            // new HardcodedChromeApp(
            //     Name: "Google Drive",
            //     Url: "https://drive.google.com",
            //     IconGlyph: "\uE753"),
        ];

        public static HardcodedChromeApp DefaultApp => AllowedApps[0];

        public static bool IsAllowedUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            return AllowedApps.Any(a =>
                string.Equals(a.Url.TrimEnd('/'), url.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        }
    }
}
