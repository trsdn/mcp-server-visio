using VisioMcp.CLI.Infrastructure;
using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using Spectre.Console.Cli;
using VisioMcp.Service;
using VisioMcp.Service.Decisions;

namespace VisioMcp.CLI.Commands;

/// <summary>
/// Checks an expectation against the current page list. Every outcome (verified, not-verified, uncertain) exits 0;
/// only errors exit 1.
/// </summary>
internal sealed class VerifyCommand : AsyncCommand<VerifyCommand.Settings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.SessionId))
            return DecisionCommandSupport.WriteError("Session ID is required. Use -s|--session <SESSION>.");

        if (string.IsNullOrWhiteSpace(settings.Expect))
            return DecisionCommandSupport.WriteError("An expectation is required. Use --expect <TEXT>.");

        try
        {
            using var scope = LocalDecision.Override(settings.Model, settings.Account, settings.Escalate);
            var result = await PageDecisionService.VerifyAsync(
                settings.Expect,
                token => DecisionCommandSupport.ReadPagesAsync(settings.SessionId, token),
                settings.AllowCloud,
                settings.Threshold,
                cancellationToken);
            FastInvocation.Output.WriteLine(JsonSerializer.Serialize(result, ServiceProtocol.JsonOptions));
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DecisionCommandSupport.WriteError(ex.Message);
        }
    }

    internal sealed class Settings : DecisionRequestSettings
    {
        [CommandOption("--expect <TEXT>")]
        [Description("Expectation to check against the current page list (page names and shape counts; max 500 characters)")]
        public string Expect { get; init; } = string.Empty;
    }
}
