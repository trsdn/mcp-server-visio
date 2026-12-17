using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using Spectre.Console.Cli;
using VisioMcp.Service;
using VisioMcp.Service.Decisions;

namespace VisioMcp.CLI.Commands;

/// <summary>
/// Runs 1-20 caller-written steps: each step observes the current page list, picks one page and page action, and
/// executes it with the step's args. Every outcome exits 0; only errors exit 1.
/// </summary>
internal sealed class RunCommand : AsyncCommand<RunCommand.Settings>
{
    private const string StepsJsonOption = "--steps-json";

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.SessionId))
            return DecisionCommandSupport.WriteError("Session ID is required. Use -s|--session <SESSION>.");

        if (string.IsNullOrWhiteSpace(settings.Goal))
            return DecisionCommandSupport.WriteError("A goal is required. Use --goal <GOAL>.");

        try
        {
            var steps = ResolveSteps(settings.Steps, settings.StepsJson, Console.In);
            using var scope = LocalDecision.Override(settings.Model, settings.Account, settings.Escalate);
            var result = await PageDecisionService.RunAsync(
                settings.Goal,
                steps,
                token => DecisionCommandSupport.ReadPagesAsync(settings.SessionId, token),
                (command, args, token) => DecisionCommandSupport.ExecuteActionAsync(settings.SessionId, command, args, token),
                settings.AllowCloud,
                settings.Threshold,
                cancellationToken);
            Console.WriteLine(JsonSerializer.Serialize(result, ServiceProtocol.JsonOptions));
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DecisionCommandSupport.WriteError(ex.Message);
        }
    }

    /// <summary>
    /// Joins <c>--steps-json -</c> into <c>--steps-json=-</c>, because Spectre.Console.Cli parses a bare
    /// <c>-</c> as an option without a name.
    /// </summary>
    internal static string[] NormalizeStdinArguments(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var result = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], StepsJsonOption, StringComparison.OrdinalIgnoreCase)
                && i + 1 < args.Length
                && args[i + 1] == "-")
            {
                result.Add($"{StepsJsonOption}=-");
                i++;
                continue;
            }

            result.Add(args[i]);
        }

        return [.. result];
    }

    /// <summary>Builds run steps from repeated --step texts or a --steps-json file (or - for stdin).</summary>
    internal static IReadOnlyList<PageDecisionStepInput> ResolveSteps(string[]? steps, string? stepsJson, TextReader stdin)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        var hasSteps = steps is { Length: > 0 };
        if (hasSteps && stepsJson is not null)
            throw new ArgumentException("Use either --step or --steps-json, not both.");

        if (stepsJson is not null)
        {
            if (string.IsNullOrWhiteSpace(stepsJson))
                throw new ArgumentException("--steps-json needs a file path or - for stdin.");
            var json = stepsJson == "-" ? stdin.ReadToEnd() : File.ReadAllText(stepsJson);
            return ParseStepsJson(json);
        }

        if (!hasSteps)
            throw new ArgumentException($"Provide 1-{LocalDecision.MaxRunSteps} steps with --step <TEXT> or --steps-json <FILE|->.");

        var result = steps!.Select(text => new PageDecisionStepInput(text)).ToArray();
        PageDecisionService.ValidateRunSteps(result);
        return result;
    }

    private static IReadOnlyList<PageDecisionStepInput> ParseStepsJson(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("--steps-json must be valid JSON containing an array of strings or step objects.", nameof(json), ex);
        }

        using (document)
        {
            try
            {
                return PageDecisionService.ParseRunSteps(document.RootElement);
            }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"--steps-json must contain valid run steps: {ex.Message}", nameof(json), ex);
            }
        }
    }

    internal sealed class Settings : DecisionRequestSettings
    {
        [CommandOption("--goal <GOAL>")]
        [Description("The overall goal the steps work towards")]
        public string Goal { get; init; } = string.Empty;

        [CommandOption("--step <TEXT>")]
        [Description("One step to run (1-200 characters); repeat for 1-20 steps in order")]
        public string[]? Steps { get; init; }

        [CommandOption("--steps-json <FILE>")]
        [Description("JSON file, or - for stdin, with 1-20 strings or {text,args} objects; args are page action parameters validated like choose (never pageIndex)")]
        public string? StepsJson { get; init; }
    }
}
