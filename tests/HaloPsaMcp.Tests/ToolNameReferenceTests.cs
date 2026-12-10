using System.ComponentModel;
using System.Reflection;
using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.Channel;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.Mcp;
using Xunit;

namespace HaloPsaMcp.Tests;

public partial class ToolNameReferenceTests {
    private const BindingFlags Members =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    [GeneratedRegex("halopsa_[a-z_]+")]
    private static partial Regex ToolToken();

    private static IEnumerable<(string Source, string Text)> Descriptions() =>
        typeof(HaloPsaMcpTools).Assembly.GetTypes().SelectMany(type =>
            Described(type.FullName!, type)
                .Concat(type.GetMembers(Members).SelectMany(member =>
                    Described($"{type.Name}.{member.Name}", member)
                        .Concat((member as MethodBase)?.GetParameters()
                            .SelectMany(p => Described($"{type.Name}.{member.Name}({p.Name})", p)) ?? []))));

    private static IEnumerable<(string Source, string Text)> Described(string source, ICustomAttributeProvider target) =>
        target.GetCustomAttributes(typeof(DescriptionAttribute), false)
            .Cast<DescriptionAttribute>()
            .Select(d => (source, d.Description));

    private static IEnumerable<(string Source, string Text)> Instructions() {
        var config = new AppConfig {
            AuthBaseUrl = "http://localhost:3000",
            PublicBaseUrl = "http://localhost:3000",
            HaloPsa = new HaloPsaSettings { Url = "https://example.halopsa.com", ClientId = "test-client" }
        };
        bool[] flags = [true, false];
        var session =
            from mode in Enum.GetValues<McpHostMode>()
            from authenticated in flags
            from readOnly in flags
            select ($"instructions {mode} auth={authenticated} ro={readOnly}",
                McpSessionInstructions.Build(config, authenticated, mode, readOnly));
        return session
            .Append(("channel instructions", ChannelNotifications.Instructions))
            .Append(("channel notice", ChannelNotifications.UntrustedNotice))
            .Concat(HaloPsaSchema.ImportantNotes.Select(n => ("schema notes", n)))
            .Concat(HaloPsaSchema.CommonTables.Select(t => ($"schema table {t.Key}", t.Value.Description)));
    }

    [Fact]
    public void Descriptions_and_instructions_only_name_registered_tools() {
        var sources = Descriptions().Concat(Instructions()).ToList();

        var unknown = sources
            .SelectMany(s => ToolToken().Matches(s.Text).Select(m => (s.Source, Name: m.Value.TrimEnd('_'))))
            .Where(t => !McpToolsets.Tools.ContainsKey(t.Name))
            .Select(t => $"{t.Source}: {t.Name}")
            .Distinct()
            .ToList();

        Assert.Contains(sources, s => s.Text.Contains("halopsa_db_catalog", StringComparison.Ordinal));
        Assert.Empty(unknown);
    }
}
