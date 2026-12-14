namespace DiscordRoute.Tests;

/// <summary>A test of Windows-only behaviour (Squirrel install layout, profile scan); skipped on other systems.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
    }
}

static class TestPaths
{
    /// <summary>Repository root: the first folder above the test binaries that holds engines/engines.lock.json.</summary>
    public static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "engines", "engines.lock.json"))) return d.FullName;
        throw new InvalidOperationException("engines/engines.lock.json not found above " + AppContext.BaseDirectory);
    }

    /// <summary>The fetched sing-box for this system, or null when engines have not been fetched in this checkout.</summary>
    public static string? SingBox()
    {
        var exe = Path.Combine(RepoRoot(), "engines", "bin", "sing-box", OperatingSystem.IsWindows() ? "sing-box.exe" : "sing-box");
        return File.Exists(exe) ? exe : null;
    }
}
