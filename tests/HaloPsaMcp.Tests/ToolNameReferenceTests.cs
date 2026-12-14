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
            from playbooksEnabled in flags
            select ($"instructions {mode} auth={authenticated} ro={readOnly} pb={playbooksEnabled}",
                McpSessionInstructions.Build(config, authenticated, mode, readOnly, playbooksEnabled));
        var prompts =
            from readOnly in flags
            from item in new (string Name, string Text)[] {
                ("prompt triage_ticket", HaloPsaMcpPrompts.BuildTriageTicketPrompt(42, "focus on priority", readOnly)),
                ("prompt triage_inbox", HaloPsaMcpPrompts.BuildTriageInboxPrompt("ticket", 10, readOnly)),
                ("prompt review_proposals", HaloPsaMcpPrompts.BuildReviewProposalsPrompt(42, readOnly)),
                ("prompt draft_reply kb", HaloPsaMcpPrompts.BuildDraftReplyPrompt(42, "concise", kbEnabled: true, readOnly)),
                ("prompt draft_reply no_kb", HaloPsaMcpPrompts.BuildDraftReplyPrompt(42, null, kbEnabled: false, readOnly)),
                ("prompt handoff_summary", HaloPsaMcpPrompts.BuildHandoffSummaryPrompt(42, readOnly)),
                ("prompt my_queue", HaloPsaMcpPrompts.BuildMyQueuePrompt("2026-12-12")),
                ("prompt client_health_check", HaloPsaMcpPrompts.BuildClientHealthCheckPrompt(10, ticketsEnabled: true)),
                ("prompt draft_kb_article", HaloPsaMcpPrompts.BuildDraftKbArticlePrompt(42)),
                ("prompt capture_playbook ticket", HaloPsaMcpPrompts.BuildCapturePlaybookPrompt(42, "investigation", null, triggersEnabled: true, readOnly)),
                ("prompt capture_playbook topic", HaloPsaMcpPrompts.BuildCapturePlaybookPrompt(null, "procedure", "Add user to shared mailbox", triggersEnabled: false, readOnly))
            }
            select ($"{item.Name} ro={readOnly}", item.Text);
        return session
            .Concat(prompts)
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
