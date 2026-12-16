using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using Spectre.Console.Cli;
using VisioMcp.Service;

namespace VisioMcp.CLI.Commands;

internal sealed class DecisionCommand : Command<DecisionCommand.Settings>
{
    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        try
        {
            object result = settings.Action.ToLowerInvariant() switch
            {
                "status" when !settings.HasConfigurationOptions => LocalDecision.Status(),
                "enable" when !settings.HasConfigurationOptions => LocalDecision.SetEnabled(true),
                "disable" when !settings.HasConfigurationOptions => LocalDecision.SetEnabled(false),
                "reset" when !settings.HasConfigurationOptions => LocalDecision.Reset(),
                "set" => LocalDecision.Configure(
                    settings.Endpoint,
                    settings.Format,
                    settings.Model,
                    settings.Auth,
                    settings.Escalate),
                "status" or "enable" or "disable" or "reset" =>
                    throw new ArgumentException($"The '{settings.Action}' action does not accept configuration options."),
                _ => throw new ArgumentException("Use decision status|enable|disable|reset|set.")
            };

            Console.WriteLine(JsonSerializer.Serialize(result, ServiceProtocol.JsonOptions));
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            Console.WriteLine(JsonSerializer.Serialize(
                new { enabled = false, valid = false, error = ex.Message },
                ServiceProtocol.JsonOptions));
            return 1;
        }
    }

    internal sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<ACTION>")]
        [Description("One of status, enable, disable, reset, or set")]
        public string Action { get; init; } = string.Empty;

        [CommandOption("--endpoint <URL>")]
        [Description("Decision service endpoint (HTTPS or loopback HTTP)")]
        public string? Endpoint { get; init; }

        [CommandOption("--format <FORMAT>")]
        [Description("Request format: systemone or decisions")]
        public string? Format { get; init; }

        [CommandOption("--model <MODEL>")]
        [Description("Decision model identifier")]
        public string? Model { get; init; }

        [CommandOption("--auth <AUTH>")]
        [Description("Authentication: gh, none, or env:VARIABLE")]
        public string? Auth { get; init; }

        [CommandOption("--escalate <MODEL>")]
        [Description("Escalation model, or none to disable escalation")]
        public string? Escalate { get; init; }

        internal bool HasConfigurationOptions =>
            Endpoint is not null || Format is not null || Model is not null || Auth is not null || Escalate is not null;
    }
}
