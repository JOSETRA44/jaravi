using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;

namespace Jaravi.McpServer;

/// <summary>
/// The JSON options the SDK uses for tool arguments and tool results.
///
/// Up to 2.0.0-preview.1 the SDK's own defaults (<see cref="McpJsonUtilities.DefaultOptions"/>)
/// left null properties out of a tool result; the stable 2.x line removed that
/// setting. On the stable SDK every tool result therefore gained fields like
/// <c>"nextStep":null</c> or <c>"queuedBehind":null</c>: tokens in the boss
/// agent's context that carry nothing, which is the opposite of what Jaravi
/// promises. These options are the SDK defaults with that one setting put back,
/// so the result a client reads stays the one it read before the upgrade.
/// Resources are unaffected: they serialize with <c>JaraviJson.Options</c> themselves.
/// </summary>
internal static class McpToolJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.MakeReadOnly();
        return options;
    }
}
