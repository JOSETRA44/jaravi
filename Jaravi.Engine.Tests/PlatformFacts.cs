namespace Jaravi.Engine.Tests;

/// <summary>
/// A test whose subject only exists on Windows (cmd.exe command-line rules,
/// drive-letter paths). It is reported as skipped elsewhere, never silently
/// passed, and the Windows CI job still runs it.
/// </summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
            Skip = "Windows-only: the behavior under test does not exist on this OS.";
    }
}

/// <summary>
/// A test that needs two directories whose names differ only in case to be two
/// different directories. That holds on Linux and is impossible on the default
/// Windows and macOS file systems, so it runs on the Linux CI job.
/// </summary>
public sealed class CaseSensitiveFileSystemFactAttribute : FactAttribute
{
    public CaseSensitiveFileSystemFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Needs a case-sensitive file system (Linux).";
    }
}

/// <summary>
/// A test whose subject only exists on Linux and macOS (XDG folders, POSIX
/// launchers). Reported as skipped on Windows; the Linux CI job runs it.
/// </summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Linux/macOS-only: the behavior under test does not exist on Windows.";
    }
}

/// <summary>
/// A test whose subject only exists on Linux (/proc). Reported as skipped on
/// Windows and macOS; the Linux CI job runs it.
/// </summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
            Skip = "Linux-only: the behavior under test relies on /proc.";
    }
}
