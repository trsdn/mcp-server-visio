using System.ComponentModel;
using System.Text.Json;
using VisioMcp.CLI.Infrastructure;
using VisioMcp.Service;
using VisioMcp.Service.Decisions;
using Spectre.Console.Cli;

namespace VisioMcp.CLI.Commands;

internal sealed class ChooseCommand : AsyncCommand<ChooseCommand.Settings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.SessionId))
        {
            Console.WriteLine(JsonSerializer.Serialize(
                new { success = false, error = "Session ID is required. Use -s|--session <SESSION>." },
                ServiceProtocol.JsonOptions));
            return 1;
        }

        if (string.IsNullOrWhiteSpace(settings.Goal))
        {
            Console.WriteLine(JsonSerializer.Serialize(
                new { success = false, error = "A goal is required." },
                ServiceProtocol.JsonOptions));
            return 1;
        }

        try
        {
            if (settings.Steps is null)
            {
                if (settings.Execute)
                    throw new ArgumentException("--execute requires --steps.");

                var suggestion = await PageDecisionService.ChooseAsync(
                    settings.Goal,
                    PageDecisionService.DecisionKind,
                    ReadPagesAsync,
                    settings.AllowCloud,
                    settings.Threshold,
                    cancellationToken);
                Console.WriteLine(JsonSerializer.Serialize(suggestion, ServiceProtocol.JsonOptions));
            }
            else
            {
                var steps = ParseSteps(settings.Steps);
                var suggestion = await PageDecisionService.ChoosePlanAsync(
                    settings.Goal,
                    PageDecisionService.DecisionKind,
                    steps,
                    ReadPagesAsync,
                    settings.AllowCloud,
                    settings.Threshold,
                    settings.Execute,
                    ExecuteActionAsync,
                    cancellationToken);
                Console.WriteLine(JsonSerializer.Serialize(suggestion, ServiceProtocol.JsonOptions));
                return suggestion.Steps.Any(step => step.Error is not null) ? 1 : 0;
            }

            return 0;

            async Task<ServiceResponse> ReadPagesAsync(CancellationToken token)
            {
                using var client = await DaemonAutoStart.EnsureAndConnectAsync(token);
                return await client.SendAsync(new ServiceRequest
                {
                    Command = "page.list",
                    SessionId = settings.SessionId
                }, token);
            }

            async Task<ServiceResponse> ExecuteActionAsync(
                string command,
                IReadOnlyDictionary<string, JsonElement> args,
                CancellationToken token)
            {
                using var client = await DaemonAutoStart.EnsureAndConnectAsync(token);
                return await client.SendAsync(new ServiceRequest
                {
                    Command = command,
                    SessionId = settings.SessionId,
                    Args = JsonSerializer.Serialize(args, ServiceProtocol.JsonOptions)
                }, token);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine(JsonSerializer.Serialize(
                new { success = false, error = ex.Message },
                ServiceProtocol.JsonOptions));
            return 1;
        }
    }

    internal sealed class Settings : CommandSettings
    {
        [CommandOption("-s|--session <SESSION>")]
        [Description("Active Visio session ID")]
        public string SessionId { get; init; } = string.Empty;

        [CommandOption("--goal <GOAL>")]
        [Description("The requested page operation to suggest")]
        public string Goal { get; init; } = string.Empty;

        [CommandOption("--allow-cloud")]
        [Description("Explicitly allow the configured decision endpoint to be a cloud service")]
        public bool AllowCloud { get; init; }

        [CommandOption("--threshold <THRESHOLD>")]
        [Description("Minimum confidence required for a selected suggestion (default: 0.75)")]
        public double Threshold { get; init; } = 0.75;

        [CommandOption("--steps <JSON>")]
        [Description("Optional JSON array of 1-10 strings or {text,args} objects; each text is 1-200 characters and args are action parameters, not sent to the model")]
        public string? Steps { get; init; }

        [CommandOption("--execute")]
        [Description("Execute the plan only if every step is selected and its args validate; stops on the first failure")]
        public bool Execute { get; init; }
    }

    internal static IReadOnlyList<PageDecisionStepInput> ParseSteps(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("--steps must be valid JSON containing an array of strings or step objects.", nameof(json), ex);
        }

        using (document)
        {
            try
            {
                return PageDecisionService.ParseSteps(document.RootElement);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"--steps must contain valid plan steps: {ex.Message}", nameof(json), ex);
            }
        }
    }
}
