using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using Spectre.Console.Cli;
using VisioMcp.Service;

namespace VisioMcp.CLI.Commands;

internal sealed class DecisionCommand : Command<DecisionCommand.Settings>
{
    internal const string SetUsage =
        "visiocli decision set [--preset ms11|luna] [--endpoint <URL>] [--format systemone|decisions] " +
        "[--model <MODEL>] [--auth gh|none|env:VARIABLE] [--account <GH_LOGIN>] [--escalate auto|luna|ms11|none|<MODEL>]";

    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        try
        {
            object? result = settings.Action.ToLowerInvariant() switch
            {
                "status" when !settings.HasConfigurationOptions => LocalDecision.Status(),
                "enable" when !settings.HasConfigurationOptions => LocalDecision.SetEnabled(true),
                "disable" when !settings.HasConfigurationOptions => LocalDecision.SetEnabled(false),
                "reset" when !settings.HasConfigurationOptions => LocalDecision.Reset(),
                "set" when !settings.HasConfigurationOptions => null,
                "set" => LocalDecision.Configure(
                    settings.Endpoint,
                    settings.Format,
                    settings.Model,
                    settings.Auth,
                    settings.Escalate,
                    settings.Account,
                    settings.Preset),
                "status" or "enable" or "disable" or "reset" =>
                    throw new ArgumentException($"The '{settings.Action}' action does not accept configuration options."),
                _ => throw new ArgumentException("Use decision status|enable|disable|reset|set.")
            };

            if (result is null)
            {
                // Nothing is written: an empty `decision set` prints its usage instead of saving.
                Console.WriteLine(JsonSerializer.Serialize(
                    new { valid = false, error = "Nothing to set.", usage = SetUsage },
                    ServiceProtocol.JsonOptions));
                return 1;
            }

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
        [Description("Escalation: auto, luna, ms11, none, or a model identifier")]
        public string? Escalate { get; init; }

        [CommandOption("--preset <PRESET>")]
        [Description("Preset: ms11 (System One, microsoft-decision-1-1) or luna (/v1/decisions, gpt-6-luna-decisions); sets endpoint, format, model and auth=gh")]
        public string? Preset { get; init; }

        [CommandOption("--account <GH_LOGIN>")]
        [Description("GitHub login whose gh token is used when auth is gh")]
        public string? Account { get; init; }

        internal bool HasConfigurationOptions =>
            Endpoint is not null || Format is not null || Model is not null || Auth is not null || Escalate is not null
            || Preset is not null || Account is not null;
    }
}
