using VisioMcp.CLI.Infrastructure;
using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using VisioMcp.Service;
using VisioMcp.Service.Decisions;
using Spectre.Console.Cli;

namespace VisioMcp.CLI.Commands;

internal sealed class ChooseCommand : AsyncCommand<ChooseCommand.Settings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.SessionId))
            return DecisionCommandSupport.WriteError("Session ID is required. Use -s|--session <SESSION>.");

        if (string.IsNullOrWhiteSpace(settings.Goal))
            return DecisionCommandSupport.WriteError("A goal is required.");

        try
        {
            using var scope = LocalDecision.Override(settings.Model, settings.Account, settings.Escalate);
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
                FastInvocation.Output.WriteLine(JsonSerializer.Serialize(suggestion, ServiceProtocol.JsonOptions));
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
                FastInvocation.Output.WriteLine(JsonSerializer.Serialize(suggestion, ServiceProtocol.JsonOptions));
                return suggestion.Steps.Any(step => step.Error is not null) ? 1 : 0;
            }

            return 0;

            Task<ServiceResponse> ReadPagesAsync(CancellationToken token) =>
                DecisionCommandSupport.ReadPagesAsync(settings.SessionId, token);

            Task<ServiceResponse> ExecuteActionAsync(
                string command,
                IReadOnlyDictionary<string, JsonElement> args,
                CancellationToken token) =>
                DecisionCommandSupport.ExecuteActionAsync(settings.SessionId, command, args, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DecisionCommandSupport.WriteError(ex.Message);
        }
    }

    internal sealed class Settings : DecisionRequestSettings
    {
        [CommandOption("--goal <GOAL>")]
        [Description("The requested page operation to suggest")]
        public string Goal { get; init; } = string.Empty;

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