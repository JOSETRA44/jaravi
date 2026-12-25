using System.Reflection;
using System.Text.RegularExpressions;
using Jaravi.Engine;
using Jaravi.McpServer.Cli;
using ModelContextProtocol.Server;

namespace Jaravi.McpServer.Tests;

/// <summary>
/// The orchestrator skill (.claude/skills/jaravi-orchestrator/SKILL.md) is what a
/// cold agent reads before driving Jaravi, so its numbered contract must describe
/// the product that exists, not the one someone remembers. Every rule cites what
/// makes it true — a published MCP tool, a CLI command and flag, a test, a file and
/// the text that implements it, or an engine option — and this test resolves every
/// citation against the real code. A renamed tool, a deleted test or a dropped flag
/// fails here instead of misleading the next agent.
/// </summary>
public class SkillContractTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static string SkillPath => Path.Combine(RepoRoot, ".claude", "skills", "jaravi-orchestrator", "SKILL.md");

    [Fact]
    public void Every_citation_in_the_skill_contract_resolves_against_the_product()
    {
        var errors = SkillContract.Validate(File.ReadAllText(SkillPath), RepoRoot);
        Assert.True(errors.Count == 0, "the skill contract cites things that do not exist:\n" + string.Join("\n", errors));
    }

    [Fact]
    public void The_contract_rules_are_numbered_in_order_and_each_cites_something()
    {
        var rules = SkillContract.Rules(File.ReadAllText(SkillPath));
        Assert.True(rules.Count >= 10, $"expected the full contract, found {rules.Count} rules");
        for (var i = 0; i < rules.Count; i++)
        {
            Assert.Equal($"C{i + 1}", rules[i].Id);
            Assert.NotEmpty(rules[i].Citations);
        }
    }

    [Fact]
    public void A_broken_citation_of_any_kind_is_reported()
    {
        // The validator itself must catch each kind of rot, or a green run means nothing.
        const string contract = """
            ## 3. Contrato del orquestador
            - **C1. Fake.** Comprobable: `tool:no_such_tool`, `cli:no-such-verb`, `cli:doctor --no-such-flag`,
              `test:DoctorFixTests.No_such_test`, `test:NoSuchClass.Anything`,
              `code:Jaravi.McpServer/NoSuchFile.cs::x`, `code:Jaravi.McpServer/JaraviTools.cs::text that is not there`,
              `config:Engine:NoSuchOption`, `bogus:thing`
            ## next
            """;
        var errors = SkillContract.Validate(contract, RepoRoot);

        foreach (var expected in new[] { "no_such_tool", "no-such-verb", "--no-such-flag", "No_such_test", "NoSuchClass",
                     "NoSuchFile.cs", "text that is not there", "NoSuchOption" })
            Assert.Contains(errors, e => e.Contains(expected));
    }

    [Fact]
    public void A_valid_citation_of_every_kind_passes()
    {
        const string contract = """
            ## 3. Contrato del orquestador
            - **C1. Real.** Comprobable: `tool:run_agent`, `cli:doctor --json`,
              `test:SkillContractTests.A_valid_citation_of_every_kind_passes`,
              `code:Jaravi.McpServer/JaraviTools.cs::run_agent`, `config:Engine:MaxReadLines`
            """;
        Assert.Empty(SkillContract.Validate(contract, RepoRoot));
    }

    private static string FindRepoRoot()
    {
        // From the test assembly, not AppContext.BaseDirectory: console runners move the latter.
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(SkillContractTests).Assembly.Location)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "jaravi.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("jaravi.sln not found above the test assembly");
    }
}

/// <summary>Parses the skill's contract section and checks each citation against the code.</summary>
internal static class SkillContract
{
    internal sealed record Rule(string Id, IReadOnlyList<(string Kind, string Value)> Citations);

    private static readonly Regex RuleStart = new(@"^- \*\*(C\d+)\.", RegexOptions.Multiline);
    private static readonly Regex Citation = new(@"`([a-z]+):([^`\n]+)`");

    public static IReadOnlyList<Rule> Rules(string skill)
    {
        var start = skill.IndexOf("## 3. Contrato", StringComparison.Ordinal);
        if (start < 0) return [];
        var end = skill.IndexOf("\n## ", start + 4, StringComparison.Ordinal);
        var section = end < 0 ? skill[start..] : skill[start..end];

        var starts = RuleStart.Matches(section).ToList();
        return [.. starts.Select((m, i) =>
        {
            var body = section[m.Index..(i + 1 < starts.Count ? starts[i + 1].Index : section.Length)];
            return new Rule(m.Groups[1].Value,
                [.. Citation.Matches(body).Select(c => (c.Groups[1].Value, c.Groups[2].Value.Trim()))]);
        })];
    }

    public static List<string> Validate(string skill, string repoRoot)
    {
        var errors = new List<string>();
        var rules = Rules(skill);
        if (rules.Count == 0) errors.Add("no '## 3. Contrato' section with '- **C<n>.' rules was found");

        var tools = typeof(JaraviTools).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .Where(n => n is not null).ToHashSet(StringComparer.Ordinal);
        var serverSource = string.Join("\n", Directory
            .EnumerateFiles(Path.Combine(repoRoot, "Jaravi.McpServer"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(File.ReadAllText));

        foreach (var rule in rules)
        foreach (var (kind, value) in rule.Citations)
        {
            var problem = kind switch
            {
                "tool" => tools.Contains(value) ? null : $"no MCP tool named '{value}'",
                "cli" => CheckCli(value, serverSource),
                "test" => CheckTest(value),
                "code" => CheckCode(value, repoRoot),
                "config" => CheckConfig(value),
                _ => $"unknown citation kind '{kind}'",
            };
            if (problem is not null) errors.Add($"{rule.Id}: `{kind}:{value}` — {problem}");
        }
        return errors;
    }

    private static string? CheckCli(string value, string serverSource)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !CliRunner.Verbs.Contains(parts[0]))
            return $"'{(parts.Length > 0 ? parts[0] : "")}' is not a jaravi-mcp command (known: {string.Join(", ", CliRunner.Verbs)})";
        foreach (var flag in parts.Skip(1).Where(p => p.StartsWith("--", StringComparison.Ordinal)))
            if (!serverSource.Contains($"\"{flag[2..]}\"", StringComparison.Ordinal))
                return $"flag '{flag}' is not read anywhere in Jaravi.McpServer";
        return null;
    }

    private static string? CheckTest(string value)
    {
        var dot = value.LastIndexOf('.');
        if (dot <= 0) return "expected Class.Method";
        var (typeName, method) = (value[..dot], value[(dot + 1)..]);
        var type = typeof(SkillContractTests).Assembly.GetTypes().FirstOrDefault(t => t.Name == typeName);
        if (type is null) return $"no test class '{typeName}' in {typeof(SkillContractTests).Assembly.GetName().Name}";
        var m = type.GetMethod(method);
        if (m is null) return $"no method '{method}' on {typeName}";
        return m.GetCustomAttributes().Any(a => a is FactAttribute) ? null : $"{typeName}.{method} is not a [Fact]/[Theory]";
    }

    private static string? CheckCode(string value, string repoRoot)
    {
        var sep = value.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0) return "expected path::text";
        var (path, text) = (value[..sep], value[(sep + 2)..]);
        var full = Path.Combine(repoRoot, path.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full)) return $"file '{path}' does not exist";
        return File.ReadAllText(full).Contains(text, StringComparison.Ordinal) ? null : $"'{path}' does not contain '{text}'";
    }

    private static string? CheckConfig(string value)
    {
        const string prefix = "Engine:";
        if (!value.StartsWith(prefix, StringComparison.Ordinal)) return "only Engine:<Option> is supported";
        return typeof(EngineOptions).GetProperty(value[prefix.Length..]) is null
            ? $"EngineOptions has no option '{value[prefix.Length..]}'"
            : null;
    }
}
