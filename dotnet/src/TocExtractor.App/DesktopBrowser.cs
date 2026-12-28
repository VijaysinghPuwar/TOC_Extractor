namespace TocExtractor.App;

/// <summary>Choose once at startup so setup, sign-in, scans and PDF printing agree.</summary>
public sealed record DesktopBrowser(bool UseGoogleChrome)
{
    public static DesktopBrowser Current { get; } = new(ChromeLocations().Any(File.Exists));

    public string Name => this.UseGoogleChrome ? "Google Chrome" : "Chromium";

    // Null keeps Playwright's default for the downloaded browser.
    public string? Channel => this.UseGoogleChrome ? "chrome" : null;

    // Never give Chrome the user's own profile or a profile from a different browser build.
    public string ProfileDirectory => this.UseGoogleChrome ? AppPaths.ChromeProfile : AppPaths.BrowserProfile;

    public Task<bool> IsReadyAsync(CancellationToken token) =>
        this.UseGoogleChrome ? Task.FromResult(true) : BrowserInstaller.IsInstalledAsync(token);

    // Standard stable-channel locations supported by the bundled Playwright driver.
    // Do not search PATH or launch a browser from the working directory.
    internal static IEnumerable<string> ChromeLocations()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
        }
        else if (OperatingSystem.IsWindows())
        {
            foreach (var variable in new[] { "LOCALAPPDATA", "ProgramFiles", "ProgramFiles(x86)" })
            {
                if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } root && Path.IsPathFullyQualified(root))
                {
                    yield return Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
                }
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            yield return "/opt/google/chrome/chrome";
        }
    }
}
