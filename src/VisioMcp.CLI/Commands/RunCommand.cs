using VisioMcp.CLI.Infrastructure;
using System.ComponentModel;
using System.Text.Json;
using LocalDecisions;
using Spectre.Console.Cli;
using VisioMcp.Service;
using VisioMcp.Service.Decisions;

namespace VisioMcp.CLI.Commands;

/// <summary>
/// Runs ordered page steps or lets the model order complete, approved shape edits.
/// Every outcome exits 0; only errors exit 1.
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
            if (settings.Allowed is not null && (settings.Steps is { Length: > 0 } || settings.StepsJson is not null))
                throw new ArgumentException("Use --allowed instead of --step or --steps-json, not together.");

            Task<ServiceResponse> ExecuteActionAsync(string command, IReadOnlyDictionary<string, JsonElement> args, CancellationToken token) =>
                DecisionCommandSupport.ExecuteActionAsync(settings.SessionId, command, args, token);

            using var scope = LocalDecision.Override(settings.Model, settings.Account, settings.Escalate);
            var result = settings.Allowed is { } allowed
                ? await ShapeDecisionService.RunAllowedAsync(
                    settings.Goal, allowed, ExecuteActionAsync, settings.AllowCloud, settings.Threshold, cancellationToken)
                : await PageDecisionService.RunAsync(
                    settings.Goal,
                    ResolveSteps(settings.Steps, settings.StepsJson, FastInvocation.Input),
                    token => DecisionCommandSupport.ReadPagesAsync(settings.SessionId, token),
                    ExecuteActionAsync,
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
            if ((string.Equals(args[i], StepsJsonOption, StringComparison.OrdinalIgnoreCase)
                || args[0] == "batch" && args[i] is "--input" or "-i")
                && i + 1 < args.Length
                && args[i + 1] == "-")
            {
                result.Add(args[0] == "batch" ? "--input=-" : $"{StepsJsonOption}=-");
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
            throw new ArgumentException($"Provide 1-{LocalDecision.MaxRunSteps} steps with --step <TEXT> or --steps-json <FILE|->, or use --allowed <JSON>.");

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

        [CommandOption("--allowed <JSON>")]
        [Description("Instead of steps, let the model order 1-20 approved {label,action,args} edits. Use public labels; local args: pageIndex, shapeName and text (text.set), altText (shape.set-alt-text) or colorHex (shape.set-fill, #RRGGBB).")]
        public string? Allowed { get; init; }
    }
}
