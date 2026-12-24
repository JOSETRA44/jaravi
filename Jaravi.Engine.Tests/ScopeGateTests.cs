using Jaravi.Core;

namespace Jaravi.Engine.Tests;

/// <summary>
/// The Scope Gate is the one hard security boundary between a sub-agent and the
/// rest of the disk, so "inside the allowed root" must mean what the file system
/// means by it, on every OS the tool installs on.
/// </summary>
public class ScopeGateTests : IDisposable
{
    private readonly string _parent = Directory.CreateTempSubdirectory("jaravi-gate-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_parent, recursive: true); } catch { }
    }

    private ScopeGate Gate(params string[] roots) => new(new EngineOptions { AllowedRoots = [.. roots] });

    [Fact]
    public void The_root_itself_and_its_descendants_are_allowed()
    {
        var root = Directory.CreateDirectory(Path.Combine(_parent, "repo")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(root, "src", "api")).FullName;

        Assert.Equal(root, Gate(root).ValidateWorkdir(root));
        Assert.Equal(child, Gate(root).ValidateWorkdir(child));
        Assert.Equal(child, Gate(root + Path.DirectorySeparatorChar).ValidateWorkdir(child));
    }

    [Fact]
    public void A_sibling_that_only_shares_a_name_prefix_is_rejected()
    {
        var root = Directory.CreateDirectory(Path.Combine(_parent, "app")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(_parent, "application")).FullName;

        Assert.Throws<ScopeGateException>(() => Gate(root).ValidateWorkdir(sibling));
    }

    [Fact]
    public void Climbing_out_with_dot_dot_is_rejected()
    {
        var root = Directory.CreateDirectory(Path.Combine(_parent, "repo")).FullName;
        Directory.CreateDirectory(Path.Combine(_parent, "secrets"));

        Assert.Throws<ScopeGateException>(() =>
            Gate(root).ValidateWorkdir(Path.Combine(root, "..", "secrets")));
    }

    [Fact]
    public void A_file_system_root_as_allowed_root_covers_what_is_below_it()
    {
        // "/" or "C:\" keeps its separator after normalization; appending another
        // one used to produce "//" or "C:\\" and reject everything below the root.
        var fsRoot = Path.GetPathRoot(_parent)!;
        Assert.Equal(_parent, Gate(fsRoot).ValidateWorkdir(_parent));
    }

    [CaseSensitiveFileSystemFact]
    public void A_directory_that_differs_only_in_case_is_a_different_directory_and_is_rejected()
    {
        // On Linux /work/Repo and /work/repo are two unrelated directories. An
        // allowed root of "Repo" must not open "repo" to a sub-agent.
        var allowed = Directory.CreateDirectory(Path.Combine(_parent, "Repo")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(_parent, "repo", "src")).FullName;

        Assert.Throws<ScopeGateException>(() => Gate(allowed).ValidateWorkdir(other));
    }

    [MacOSFact]
    public void On_the_default_macos_file_system_a_path_that_differs_only_in_case_is_the_same_directory_and_is_accepted()
    {
        // PathScope compares case-insensitively on macOS because the default APFS
        // volume does. Pin both halves on a real Mac: the file system treats the
        // two spellings as one directory, and so must the gate, otherwise a user
        // who types "~/Code/repo" for a root created as "~/code/Repo" is refused.
        var allowed = Directory.CreateDirectory(Path.Combine(_parent, "Repo")).FullName;
        var spelledDifferently = Path.Combine(_parent, "rEPO");

        Assert.True(Directory.Exists(spelledDifferently),
            "this volume is case-sensitive, so PathScope's macOS assumption does not hold here");
        Assert.Equal(spelledDifferently, Gate(allowed).ValidateWorkdir(spelledDifferently));
    }

    [Fact]
    public void Paths_compare_the_way_the_platform_file_system_does()
    {
        Assert.Equal(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            PathScope.Comparison == StringComparison.OrdinalIgnoreCase);
    }
}
