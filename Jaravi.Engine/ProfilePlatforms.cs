using Jaravi.Core;
using Jaravi.Core.Models;

namespace Jaravi.Engine;

/// <summary>
/// Picks the launch line of an agent profile for the operating system Jaravi is
/// running on.
///
/// Why this exists: the shipped agents.json was written for Windows, where the
/// npm .cmd shims go through cmd.exe and mangle multi-line briefs, so most
/// profiles launch <c>node {npmRoot}\pkg\entry.js</c> and the demos run
/// <c>cmd.exe</c>. On Linux and macOS every one of those lines points at nothing:
/// measured on Linux, 4 of 11 profiles failed to start and 6 more started node on
/// a script path containing backslashes and died with MODULE_NOT_FOUND. There the
/// npm launcher is a symlink with a shebang, which receives argv verbatim, so the
/// bare command name on PATH is both the simple and the correct choice.
///
/// A profile carries one base launch line plus optional per-OS replacements in
/// <see cref="AgentProfile.Platforms"/>. Resolution happens once, at load, before
/// placeholder expansion, so spawn, 'agents', 'doctor' and the drift check all see
/// the same concrete command.
/// </summary>
public static class ProfilePlatforms
{
    public const string Windows = "windows";
    public const string Linux = "linux";
    public const string MacOS = "macos";
    public const string Unix = "unix";

    private static readonly string[] Known = [Windows, Linux, MacOS, Unix];

    /// <summary>The OS key of this process: "windows", "linux", "macos", or "unix" for other Unix-likes.</summary>
    public static string Current =>
        OperatingSystem.IsWindows() ? Windows
        : OperatingSystem.IsMacOS() ? MacOS
        : OperatingSystem.IsLinux() ? Linux
        : Unix;

    /// <summary>Applies the matching override for the running OS.</summary>
    public static AgentProfile Resolve(AgentProfile profile) => Resolve(profile, Current);

    /// <summary>
    /// Applies the most specific override for <paramref name="os"/>: the exact OS
    /// key first, then "unix" for any non-Windows OS, else the base line unchanged.
    /// Taking the OS as a parameter lets every platform's result be tested on any
    /// machine.
    /// </summary>
    public static AgentProfile Resolve(AgentProfile profile, string os)
    {
        if (profile.Platforms is not { Count: > 0 } platforms) return profile;

        // A misspelled key ("linx", "mac") would otherwise be ignored without a
        // word, and the profile would keep its Windows line on exactly the machine
        // the author was trying to fix.
        var unknown = platforms.Keys.FirstOrDefault(k => !Known.Contains(k, StringComparer.OrdinalIgnoreCase));
        if (unknown is not null)
            throw new JaraviException(
                $"Agent profile '{profile.Id}': unknown platform '{unknown}' in \"platforms\". "
                + $"Use {string.Join(", ", Known)}.");

        var chosen = Find(platforms, os)
                     ?? (string.Equals(os, Windows, StringComparison.OrdinalIgnoreCase) ? null : Find(platforms, Unix));
        if (chosen is null) return profile;

        return profile with
        {
            Command = chosen.Command ?? profile.Command,
            Args = chosen.Args ?? profile.Args,
            Live = profile.Live is null || chosen.Live is null ? profile.Live : profile.Live with
            {
                Command = chosen.Live.Command ?? profile.Live.Command,
                Args = chosen.Live.Args ?? profile.Live.Args,
            },
        };
    }

    private static PlatformOverride? Find(IReadOnlyDictionary<string, PlatformOverride> platforms, string key) =>
        platforms.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
}
