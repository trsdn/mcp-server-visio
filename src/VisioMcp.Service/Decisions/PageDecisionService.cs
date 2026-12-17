using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using LocalDecisions;
using VisioMcp.Core.Attributes;
using VisioMcp.Core.Commands.Page;
using VisioMcp.Core.Models;
using VisioMcp.Generated;

namespace VisioMcp.Service.Decisions;

public sealed record PageDecisionSuggestion(
    string Outcome,
    string? TargetPage,
    string? TargetPageName,
    string? Action,
    double? TargetConfidence,
    double? ActionConfidence,
    string Model,
    long DecisionMs)
{
    public bool Escalated { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }

    /// <summary>collect (reading the page list), decide and total milliseconds.</summary>
    public IReadOnlyDictionary<string, long> TimingsMs { get; init; } = new Dictionary<string, long>();
}

/// <summary>
/// A <see cref="VerifyResult"/> for the current page list plus collect, decide and total milliseconds.
/// </summary>
public sealed record PageDecisionVerification(
    string Outcome,
    string Expectation,
    double? Probability,
    double Threshold,
    string Model,
    long DecisionMs)
{
    /// <summary>True when the escalation model answered.</summary>
    public bool Escalated { get; init; }

    /// <summary>Input tokens reported by the decision endpoint(s).</summary>
    public int InputTokens { get; init; }

    /// <summary>Output tokens reported by the decision endpoint(s).</summary>
    public int OutputTokens { get; init; }

    /// <summary>collect (reading the page list), decide and total milliseconds.</summary>
    public IReadOnlyDictionary<string, long> TimingsMs { get; init; } = new Dictionary<string, long>();
}

public sealed record PageDecisionPlanStep(
    int Step,
    string Text,
    string Outcome,
    string? TargetPage,
    string? TargetPageName,
    string? TargetPageId,
    string? Action,
    double? TargetConfidence,
    double? ActionConfidence)
{
    public string? Model { get; init; }
    public bool Executed { get; init; }
    public JsonElement? Result { get; init; }
    public string? Error { get; init; }
}

public sealed record PageDecisionPlanSuggestion(
    string Outcome,
    IReadOnlyList<PageDecisionPlanStep> Steps,
    string Model,
    long DecisionMs)
{
    public int Escalations { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    public bool Success { get; init; } = true;

    /// <summary>collect (reading the page list), decide, execute (when executing) and total milliseconds.</summary>
    public IReadOnlyDictionary<string, long> TimingsMs { get; init; } = new Dictionary<string, long>();
}

public sealed record PageDecisionStepInput(
    string Text,
    IReadOnlyDictionary<string, JsonElement>? Args = null);

internal sealed record PageActionArgument(string Name, Type Type, bool Required);

/// <summary>
/// Builds a bounded page/action context, requests a plan, and optionally executes it after full preflight.
/// </summary>
public static class PageDecisionService
{
    public const int MaximumTargetPages = 50;
    public const int MaximumLabelLength = 160;
    public const string DecisionKind = "page";

    /// <summary>Decision kind used when verifying an expectation against the page list.</summary>
    public const string VerifyKind = "document";

    /// <summary>Maximum expectation length accepted by verify.</summary>
    public const int MaximumExpectationLength = 500;

    private static readonly IReadOnlyList<string> PageActions = ServiceRegistry.Page.ValidActions
        .Where(action => action is not "list" and not "create")
        .Select(action => $"page.{action}")
        .ToArray();

    // Short meanings sent with the action labels; without them the model abstains on verbs like page.layout-page.
    private static readonly Dictionary<string, string> DecisionActionDescriptions = new(StringComparer.Ordinal)
    {
        ["page.delete"] = "remove a page",
        ["page.read"] = "read a page's shapes and content",
        ["page.set-name"] = "rename a page",
        ["page.layout-page"] = "automatically lay out (arrange) all shapes on a page",
        ["page.layout-selection"] = "automatically lay out only the selected shapes",
        ["page.incremental-layout"] = "re-layout after small changes, keeping the current arrangement",
        ["page.set-back-page"] = "use a background page behind this page",
        ["page.set-background"] = "turn this page into a background page",
        ["page.read-background"] = "read which background page a page uses",
        ["page.clear-back-page"] = "stop using a background page"
    };
    private static readonly NullabilityInfoContext Nullability = new();
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<PageActionArgument>> PageActionArguments =
        BuildPageActionArguments();

    public static IReadOnlyList<string> AvailableActions => PageActions;

    public static IReadOnlyDictionary<string, string> BuildTargets(PageListResult pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Pages.Count > MaximumTargetPages)
            throw new ArgumentException("Page selection supports at most 50 pages; no partial drawing was sent.", nameof(pages));

        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var page in pages.Pages.OrderBy(page => page.PageIndex))
        {
            if (page.PageIndex < 1)
                throw new InvalidDataException("Invalid page index in page.list response.");
            var id = page.PageIndex.ToString(CultureInfo.InvariantCulture);
            var name = SanitizeLabel(page.Name);
            var shapeSummary = page.ShapeCount > 0 ? $" ({page.ShapeCount} shapes)" : string.Empty;
            var label = $"Page {id}: {name}{shapeSummary}";
            targets.Add(id, label[..Math.Min(label.Length, MaximumLabelLength)]);
        }

        return targets;
    }

    public static Task<PageDecisionSuggestion> ChooseAsync(
        string goal,
        string kind,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default)
    {
        return ChooseAsync(
            goal,
            kind,
            readPages,
            allowCloudConsent => LocalDecision.EnsureEnabled(allowCloudConsent, prefetch: true),
            allowCloud,
            threshold,
            cancellationToken: cancellationToken);
    }

    internal static async Task<PageDecisionSuggestion> ChooseAsync(
        string goal,
        string kind,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        Action<bool> ensureEnabled,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readPages);
        ArgumentNullException.ThrowIfNull(ensureEnabled);
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ValidateThreshold(threshold);

        var total = Stopwatch.StartNew();
        ensureEnabled(allowCloud);
        cancellationToken.ThrowIfCancellationRequested();

        var timer = Stopwatch.StartNew();
        var (pageList, targets) = await CollectAsync(
            readPages,
            "Unable to list pages for the decision.",
            cancellationToken).ConfigureAwait(false);
        var collectMs = timer.ElapsedMilliseconds;
        timer.Restart();
        var decision = await LocalDecision.ChooseAsync(
            goal,
            kind,
            targets,
            PageActions,
            allowCloud,
            threshold,
            DecisionActionDescriptions,
            cancellationToken).ConfigureAwait(false);
        var decideMs = timer.ElapsedMilliseconds;

        var selected = string.Equals(decision.Outcome, "selected", StringComparison.OrdinalIgnoreCase)
            && decision.Target is not null
            && targets.ContainsKey(decision.Target)
            && decision.Action is not null
            && PageActions.Contains(decision.Action, StringComparer.Ordinal);
        var target = selected ? decision.Target : null;
        var targetName = selected
            ? pageList.Pages.FirstOrDefault(page =>
                string.Equals(page.PageIndex.ToString(CultureInfo.InvariantCulture), target, StringComparison.Ordinal))?.Name
            : null;
        targetName = targetName is null ? null : SanitizeLabel(targetName);
        if (targetName?.Length > MaximumLabelLength)
        {
            targetName = targetName[..MaximumLabelLength];
        }

        return new PageDecisionSuggestion(
            selected ? "selected" : "abstained",
            target,
            targetName,
            selected ? decision.Action : null,
            decision.TargetConfidence,
            decision.ActionConfidence,
            decision.Model,
            decision.DecisionMs)
        {
            Escalated = decision.Escalated,
            InputTokens = decision.InputTokens,
            OutputTokens = decision.OutputTokens,
            TimingsMs = new Dictionary<string, long>
            {
                ["collect"] = collectMs,
                ["decide"] = decideMs,
                ["total"] = total.ElapsedMilliseconds
            }
        };
    }

    public static Task<PageDecisionPlanSuggestion> ChoosePlanAsync(
        string goal,
        string kind,
        IReadOnlyList<string> steps,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return ChoosePlanAsync(
            goal,
            kind,
            steps.Select(step => new PageDecisionStepInput(step)).ToArray(),
            readPages,
            allowCloudConsent => LocalDecision.EnsureEnabled(allowCloudConsent, prefetch: true),
            allowCloud,
            threshold,
            cancellationToken: cancellationToken);
    }

    public static Task<PageDecisionPlanSuggestion> ChoosePlanAsync(
        string goal,
        string kind,
        IReadOnlyList<PageDecisionStepInput> steps,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        bool allowCloud = false,
        double threshold = 0.75,
        bool execute = false,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>>? executeAction = null,
        CancellationToken cancellationToken = default) =>
        ChoosePlanAsync(
            goal,
            kind,
            steps,
            readPages,
            allowCloudConsent => LocalDecision.EnsureEnabled(allowCloudConsent, prefetch: true),
            allowCloud,
            threshold,
            execute,
            executeAction,
            cancellationToken);

    internal static Task<PageDecisionPlanSuggestion> ChoosePlanAsync(
        string goal,
        string kind,
        IReadOnlyList<string> steps,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        Action<bool> ensureEnabled,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return ChoosePlanAsync(
            goal,
            kind,
            steps.Select(step => new PageDecisionStepInput(step)).ToArray(),
            readPages,
            ensureEnabled,
            allowCloud,
            threshold,
            cancellationToken: cancellationToken);
    }

    internal static async Task<PageDecisionPlanSuggestion> ChoosePlanAsync(
        string goal,
        string kind,
        IReadOnlyList<PageDecisionStepInput> steps,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        Action<bool> ensureEnabled,
        bool allowCloud = false,
        double threshold = 0.75,
        bool execute = false,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>>? executeAction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readPages);
        ArgumentNullException.ThrowIfNull(ensureEnabled);
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ValidateSteps(steps);
        ValidateThreshold(threshold);
        if (execute && executeAction is null)
            throw new ArgumentNullException(nameof(executeAction), "An action executor is required when execute is enabled.");

        var total = Stopwatch.StartNew();
        ensureEnabled(allowCloud);
        cancellationToken.ThrowIfCancellationRequested();

        var timer = Stopwatch.StartNew();
        var (pageList, targets) = await CollectAsync(
            readPages,
            "Unable to list pages for the decision.",
            cancellationToken).ConfigureAwait(false);
        var collectMs = timer.ElapsedMilliseconds;
        timer.Restart();
        var decision = await LocalDecision.ChoosePlanAsync(
            goal,
            kind,
            targets,
            PageActions,
            steps.Select(step => step.Text).ToArray(),
            allowCloud,
            threshold,
            DecisionActionDescriptions,
            cancellationToken).ConfigureAwait(false);
        var decideMs = timer.ElapsedMilliseconds;

        var results = new List<PageDecisionPlanStep>(decision.Steps.Count);
        foreach (var step in decision.Steps)
        {
            var selected = string.Equals(step.Outcome, "selected", StringComparison.OrdinalIgnoreCase)
                && step.Target is not null
                && targets.ContainsKey(step.Target)
                && step.Action is not null
                && PageActions.Contains(step.Action, StringComparer.Ordinal);
            var page = selected
                ? pageList.Pages.FirstOrDefault(page =>
                    string.Equals(page.PageIndex.ToString(CultureInfo.InvariantCulture), step.Target, StringComparison.Ordinal))
                : null;
            selected &= page is not null;

            var pageName = selected && page is not null ? SanitizeLabel(page.Name) : null;
            if (pageName?.Length > MaximumLabelLength)
            {
                pageName = pageName[..MaximumLabelLength];
            }

            results.Add(new PageDecisionPlanStep(
                step.Step,
                step.Text,
                selected ? "selected" : "abstained",
                selected ? step.Target : null,
                pageName,
                selected && !string.IsNullOrWhiteSpace(page?.PageId) ? page.PageId : null,
                selected ? step.Action : null,
                step.TargetConfidence,
                step.ActionConfidence)
            {
                Model = step.Model
            });
        }

        var executionSucceeded = true;
        long? executeMs = null;
        if (execute)
        {
            timer.Restart();
            for (var index = 0; index < results.Count; index++)
            {
                if (results[index].Outcome != "selected")
                    continue;

                try
                {
                    _ = ValidateActionArguments(steps[index], results[index].Action!);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    results[index] = results[index] with { Error = ex.Message };
                    executionSucceeded = false;
                }
            }

            for (var index = 0; index < results.Count; index++)
            {
                if (results[index].Outcome == "selected")
                    continue;

                var abstainedStep = results[index];
                results[index] = abstainedStep with
                {
                    Error = abstainedStep.Error
                        ?? $"Plan execution needs every step resolved; step {abstainedStep.Step} abstained."
                };
                executionSucceeded = false;
            }

            if (executionSucceeded)
            {
                for (var index = 0; index < results.Count; index++)
                {
                    var planStep = results[index];
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var currentResponse = await readPages(cancellationToken).ConfigureAwait(false);
                        var currentPages = DeserializePageList(currentResponse, "Unable to resolve the current page before execution.");
                        var currentPage = ResolveCurrentPage(currentPages, planStep);
                        var actionArgs = BuildExecutionArgs(steps[index], planStep.Action!, currentPage.PageIndex);
                        var actionResponse = await executeAction!(
                            planStep.Action!,
                            actionArgs,
                            cancellationToken).ConfigureAwait(false);
                        results[index] = planStep with
                        {
                            Executed = true,
                            Result = ParseResult(actionResponse.Result),
                            Error = actionResponse.Success ? null : actionResponse.ErrorMessage ?? "The page action failed."
                        };
                        if (!actionResponse.Success)
                        {
                            executionSucceeded = false;
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        results[index] = planStep with { Error = ex.Message };
                        executionSucceeded = false;
                        break;
                    }
                }
            }

            executeMs = timer.ElapsedMilliseconds;
        }

        var timings = new Dictionary<string, long>
        {
            ["collect"] = collectMs,
            ["decide"] = decideMs
        };
        if (executeMs is { } executionMs)
            timings["execute"] = executionMs;
        timings["total"] = total.ElapsedMilliseconds;

        var selectedCount = results.Count(step => step.Outcome == "selected");
        var outcome = selectedCount == results.Count
            ? "selected"
            : selectedCount == 0 ? "abstained" : "partial";
        return new PageDecisionPlanSuggestion(outcome, results, decision.Model, decision.DecisionMs)
        {
            Escalations = decision.Escalations,
            InputTokens = decision.InputTokens,
            OutputTokens = decision.OutputTokens,
            Success = executionSucceeded,
            TimingsMs = timings
        };
    }

    /// <summary>
    /// Runs caller-written steps one at a time through <see cref="LocalDecision.RunAsync"/>: each step observes the
    /// current page list (the same candidates <c>choose</c> uses), resolves one page and page action, and executes it
    /// like plan execution does. Arguments are validated against the chosen action before it runs.
    /// </summary>
    public static Task<RunResult> RunAsync(
        string goal,
        IReadOnlyList<PageDecisionStepInput> steps,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>> executeAction,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            goal,
            steps,
            readPages,
            executeAction,
            allowCloudConsent => LocalDecision.EnsureEnabled(allowCloudConsent, prefetch: true),
            allowCloud,
            threshold,
            cancellationToken);

    internal static async Task<RunResult> RunAsync(
        string goal,
        IReadOnlyList<PageDecisionStepInput> steps,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>> executeAction,
        Action<bool> ensureEnabled,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readPages);
        ArgumentNullException.ThrowIfNull(executeAction);
        ArgumentNullException.ThrowIfNull(ensureEnabled);
        ArgumentException.ThrowIfNullOrWhiteSpace(goal);
        ValidateRunSteps(steps);
        ValidateThreshold(threshold);

        ensureEnabled(allowCloud);
        cancellationToken.ThrowIfCancellationRequested();

        PageListResult? observed = null;
        return await LocalDecision.RunAsync(
            goal,
            DecisionKind,
            steps.Select(ToRunStep).ToArray(),
            ObserveAsync,
            (step, target, action, token) => ActAsync(ToStepInput(step), target, action, observed, readPages, executeAction, token),
            allowCloud,
            threshold,
            DecisionActionDescriptions,
            cancellationToken).ConfigureAwait(false);

        async Task<RunObservation> ObserveAsync(CancellationToken token)
        {
            var (pages, targets) = await CollectAsync(readPages, "Unable to list pages for the run.", token).ConfigureAwait(false);
            observed = pages;
            return new RunObservation(targets, PageActions, BuildSignature(targets));
        }
    }

    /// <summary>
    /// Checks whether an expectation holds for the current page list. The observed state is the compact JSON of the
    /// same page candidates <c>choose</c> collects; page contents are not read.
    /// </summary>
    public static Task<PageDecisionVerification> VerifyAsync(
        string expectation,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default) =>
        VerifyAsync(
            expectation,
            readPages,
            allowCloudConsent => LocalDecision.EnsureEnabled(allowCloudConsent, prefetch: true),
            allowCloud,
            threshold,
            cancellationToken);

    internal static async Task<PageDecisionVerification> VerifyAsync(
        string expectation,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        Action<bool> ensureEnabled,
        bool allowCloud = false,
        double threshold = 0.75,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readPages);
        ArgumentNullException.ThrowIfNull(ensureEnabled);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectation);
        if (expectation.Length > MaximumExpectationLength)
            throw new ArgumentException($"The expectation must be at most {MaximumExpectationLength} characters.", nameof(expectation));
        ValidateThreshold(threshold);

        var total = Stopwatch.StartNew();
        ensureEnabled(allowCloud);
        cancellationToken.ThrowIfCancellationRequested();

        var timer = Stopwatch.StartNew();
        var (_, targets) = await CollectAsync(
            readPages,
            "Unable to list pages for verification.",
            cancellationToken).ConfigureAwait(false);
        var observedState = BuildObservedState(targets);
        var collectMs = timer.ElapsedMilliseconds;
        timer.Restart();
        var result = await LocalDecision.VerifyAsync(
            expectation,
            VerifyKind,
            observedState,
            allowCloud,
            threshold,
            cancellationToken).ConfigureAwait(false);
        var decideMs = timer.ElapsedMilliseconds;

        return new PageDecisionVerification(
            result.Outcome,
            result.Expectation,
            result.Probability,
            result.Threshold,
            result.Model,
            result.DecisionMs)
        {
            Escalated = result.Escalated,
            InputTokens = result.InputTokens,
            OutputTokens = result.OutputTokens,
            TimingsMs = new Dictionary<string, long>
            {
                ["collect"] = collectMs,
                ["decide"] = decideMs,
                ["total"] = total.ElapsedMilliseconds
            }
        };
    }

    /// <summary>The run signature: the joined page labels, so an unchanged page list is detected as stuck.</summary>
    public static string BuildSignature(IReadOnlyDictionary<string, string> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return string.Join('\n', targets.Values);
    }

    /// <summary>The compact JSON page state sent to verify: the same labels <c>choose</c> sends as targets.</summary>
    public static string BuildObservedState(IReadOnlyDictionary<string, string> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        return JsonSerializer.Serialize(new { pages = targets.Values });
    }

    private static async Task<object?> ActAsync(
        PageDecisionStepInput step,
        string target,
        string action,
        PageListResult? observed,
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        Func<string, IReadOnlyDictionary<string, JsonElement>, CancellationToken, Task<ServiceResponse>> executeAction,
        CancellationToken cancellationToken)
    {
        var actionArgs = ValidateActionArguments(step, action);
        var selected = observed?.Pages.FirstOrDefault(page =>
                string.Equals(page.PageIndex.ToString(CultureInfo.InvariantCulture), target, StringComparison.Ordinal))
            ?? throw new StaleTargetException($"Page {target} is no longer in the page list.");

        var currentResponse = await readPages(cancellationToken).ConfigureAwait(false);
        var currentPages = DeserializePageList(currentResponse, "Unable to resolve the current page before execution.");
        var currentPage = FindPage(currentPages, selected.PageId, selected.Name)
            ?? throw new StaleTargetException($"The selected page '{SanitizeLabel(selected.Name)}' no longer exists.");
        actionArgs["pageIndex"] = JsonSerializer.SerializeToElement(currentPage.PageIndex);

        var actionResponse = await executeAction(action, actionArgs, cancellationToken).ConfigureAwait(false);
        if (!actionResponse.Success)
            throw new InvalidOperationException(actionResponse.ErrorMessage ?? "The page action failed.");
        return ParseResult(actionResponse.Result);
    }

    private static RunStepInput ToRunStep(PageDecisionStepInput step) =>
        new(step.Text, step.Args is null ? null : JsonSerializer.SerializeToElement(step.Args));

    private static PageDecisionStepInput ToStepInput(RunStepInput step)
    {
        if (step.Args is not { ValueKind: JsonValueKind.Object } args)
            return new PageDecisionStepInput(step.Text);

        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var argument in args.EnumerateObject())
            values[argument.Name] = argument.Value.Clone();
        return new PageDecisionStepInput(step.Text, values);
    }

    public static IReadOnlyList<PageDecisionStepInput> ParseSteps(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Plan steps must be a JSON array of strings or objects.", nameof(element));

        var steps = ParseStepItems(element);
        ValidateSteps(steps);
        return steps;
    }

    /// <summary>
    /// Parses run steps: a JSON array of 1-20 strings or <c>{"text":"...","args":{...}}</c> objects. Arguments are
    /// validated against the chosen page action before it runs; <c>pageIndex</c> is resolved from the chosen page.
    /// </summary>
    public static IReadOnlyList<PageDecisionStepInput> ParseRunSteps(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Run steps must be a JSON array of strings or objects.", nameof(element));

        var steps = ParseStepItems(element);
        ValidateRunSteps(steps);
        return steps;
    }

    /// <summary>Validates 1-20 run steps of 1-200 characters with optional arguments (never <c>pageIndex</c>).</summary>
    public static void ValidateRunSteps(IReadOnlyList<PageDecisionStepInput> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count is < 1 or > LocalDecision.MaxRunSteps)
        {
            throw new ArgumentException(
                $"Provide 1-{LocalDecision.MaxRunSteps} run steps; each must contain 1-200 characters.",
                nameof(steps));
        }

        foreach (var step in steps)
        {
            if (step is null || string.IsNullOrWhiteSpace(step.Text) || step.Text.Length > 200)
                throw new ArgumentException("Each run step must be a non-empty string of 1-200 characters.", nameof(steps));
            ValidateArgumentsBeforeDecision(step.Args);
        }
    }

    private static List<PageDecisionStepInput> ParseStepItems(JsonElement element)
    {
        var steps = new List<PageDecisionStepInput>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                steps.Add(new PageDecisionStepInput(item.GetString()!));
                continue;
            }

            if (item.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Each plan step must be a string or an object with text and optional args.", nameof(element));

            string? text = null;
            Dictionary<string, JsonElement>? args = null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in item.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    throw new ArgumentException($"Plan step contains duplicate property '{property.Name}'.", nameof(element));

                if (property.NameEquals("text"))
                {
                    if (property.Value.ValueKind != JsonValueKind.String)
                        throw new ArgumentException("Each plan step object must have a string text property.", nameof(element));
                    text = property.Value.GetString();
                }
                else if (property.NameEquals("args"))
                {
                    if (property.Value.ValueKind != JsonValueKind.Object)
                        throw new ArgumentException("Plan step args must be an object.", nameof(element));

                    args = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                    foreach (var argument in property.Value.EnumerateObject())
                    {
                        if (!args.TryAdd(argument.Name, argument.Value.Clone()))
                            throw new ArgumentException($"Plan step args contain duplicate property '{argument.Name}'.", nameof(element));
                    }
                }
                else
                {
                    throw new ArgumentException($"Plan step objects accept only text and args; '{property.Name}' is not supported.", nameof(element));
                }
            }

            if (text is null)
                throw new ArgumentException("Each plan step object must have a string text property.", nameof(element));
            steps.Add(new PageDecisionStepInput(text, args));
        }

        return steps;
    }

    public static void ValidateSteps(IReadOnlyList<string> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ValidateSteps(steps.Select(step => new PageDecisionStepInput(step)).ToArray());
    }

    public static void ValidateSteps(IReadOnlyList<PageDecisionStepInput> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count is < 1 or > LocalDecision.MaxPlanSteps)
        {
            throw new ArgumentException(
                $"Provide 1-{LocalDecision.MaxPlanSteps} plan steps; each must contain 1-200 characters.",
                nameof(steps));
        }

        foreach (var step in steps)
        {
            if (step is null || string.IsNullOrWhiteSpace(step.Text) || step.Text.Length > 200)
                throw new ArgumentException("Each plan step must be a non-empty string of 1-200 characters.", nameof(steps));
            ValidateArgumentsBeforeDecision(step.Args);
        }
    }

    private static PageListResult DeserializePageList(ServiceResponse response, string fallback)
    {
        if (!response.Success || string.IsNullOrWhiteSpace(response.Result))
            throw new InvalidOperationException(response.ErrorMessage ?? fallback);

        var pageList = JsonSerializer.Deserialize<PageListResult>(response.Result, ServiceProtocol.JsonOptions)
            ?? throw new InvalidOperationException("The page.list response was empty.");
        if (!pageList.Success)
            throw new InvalidOperationException(pageList.ErrorMessage ?? "page.list returned an error.");
        return pageList;
    }

    private static PageInfo ResolveCurrentPage(PageListResult pages, PageDecisionPlanStep step) =>
        FindPage(pages, step.TargetPageId, step.TargetPageName)
            ?? throw new InvalidOperationException(
                $"The selected page '{step.TargetPageName ?? step.TargetPageId ?? step.TargetPage}' no longer exists.");

    private static PageInfo? FindPage(PageListResult pages, string? pageId, string? name)
    {
        PageInfo? page = null;
        if (!string.IsNullOrWhiteSpace(pageId))
        {
            page = pages.Pages.FirstOrDefault(candidate =>
                string.Equals(candidate.PageId, pageId, StringComparison.Ordinal));
        }

        return page ?? pages.Pages.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<(PageListResult Pages, IReadOnlyDictionary<string, string> Targets)> CollectAsync(
        Func<CancellationToken, Task<ServiceResponse>> readPages,
        string fallback,
        CancellationToken cancellationToken)
    {
        var response = await readPages(cancellationToken).ConfigureAwait(false);
        var pageList = DeserializePageList(response, fallback);
        return (pageList, BuildTargets(pageList));
    }

    private static void ValidateThreshold(double threshold)
    {
        if (!double.IsFinite(threshold) || threshold is < 0.5 or > 1)
            throw new ArgumentException("Threshold must be between 0.5 and 1.", nameof(threshold));
    }

    private static Dictionary<string, JsonElement> BuildExecutionArgs(
        PageDecisionStepInput input,
        string action,
        int currentPageIndex)
    {
        var result = ValidateActionArguments(input, action);
        result["pageIndex"] = JsonSerializer.SerializeToElement(currentPageIndex);
        return result;
    }

    private static Dictionary<string, JsonElement> ValidateActionArguments(PageDecisionStepInput input, string action)
    {
        if (!action.StartsWith("page.", StringComparison.Ordinal)
            || !PageActionArguments.TryGetValue(action["page.".Length..], out var allowedArguments))
            throw new InvalidOperationException($"Page action '{action}' does not support execution.");

        var values = input.Args ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in values.Keys)
        {
            if (!allowedArguments.Any(argument =>
                    argument.Name != "pageIndex" && argument.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"Argument '{name}' is not accepted by '{action}'.");
        }

        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var argument in allowedArguments.Where(argument => argument.Name != "pageIndex"))
        {
            if (values.TryGetValue(argument.Name, out var value))
            {
                ValidateArgumentValue(argument, value, action);
                result[argument.Name] = value;
            }
            else if (argument.Required)
            {
                throw new ArgumentException($"Argument '{argument.Name}' is required by '{action}'.");
            }
        }

        return result;
    }

    private static void ValidateArgumentsBeforeDecision(IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (args is null)
            return;

        foreach (var (name, value) in args)
        {
            if (name.Equals("pageIndex", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Do not provide pageIndex in step args; the selected page index is resolved immediately before execution.");

            var possibleArguments = PageActionArguments.Values
                .SelectMany(arguments => arguments)
                .Where(argument => argument.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (possibleArguments.Length == 0)
                throw new ArgumentException($"Unknown page action argument '{name}'.");
            if (!possibleArguments.Any(argument => IsValidArgumentValue(argument, value)))
                throw new ArgumentException($"The value for page action argument '{name}' has an invalid type.");
        }
    }

    private static void ValidateArgumentValue(PageActionArgument argument, JsonElement value, string action)
    {
        if (!IsValidArgumentValue(argument, value))
            throw new ArgumentException($"The value for argument '{argument.Name}' is invalid for '{action}'.");
    }

    private static bool IsValidArgumentValue(PageActionArgument argument, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return !argument.Required && (!argument.Type.IsValueType || Nullable.GetUnderlyingType(argument.Type) is not null);

        try
        {
            _ = JsonSerializer.Deserialize(value.GetRawText(), argument.Type, ServiceProtocol.JsonOptions);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static Dictionary<string, IReadOnlyList<PageActionArgument>> BuildPageActionArguments()
    {
        var result = new Dictionary<string, IReadOnlyList<PageActionArgument>>(StringComparer.Ordinal);
        foreach (var method in typeof(IPageCommands).GetMethods())
        {
            var action = method.GetCustomAttribute<ServiceActionAttribute>()?.Action;
            if (action is null || !PageActions.Contains($"page.{action}", StringComparer.Ordinal))
                continue;

            var arguments = method.GetParameters()
                .Where(parameter => parameter.Name is not "batch")
                .Select(parameter =>
                {
                    var name = JsonNamingPolicy.CamelCase.ConvertName(parameter.Name!);
                    var nullability = Nullability.Create(parameter).ReadState;
                    var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
                    var required = !parameter.IsOptional
                        && !parameter.HasDefaultValue
                        && (type.IsValueType ? Nullable.GetUnderlyingType(parameter.ParameterType) is null
                            : nullability == NullabilityState.NotNull);
                    return new PageActionArgument(name, parameter.ParameterType, required);
                })
                .ToArray();
            result[action] = arguments;
        }

        return result;
    }

    private static JsonElement? ParseResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return null;
        try
        {
            using var document = JsonDocument.Parse(result);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(result);
        }
    }

    private static string SanitizeLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "(unnamed)";
        }

        var sanitized = string.Concat(value.Select(character =>
            char.IsControl(character) ? ' ' : character)).Trim();
        return string.IsNullOrEmpty(sanitized) ? "(unnamed)" : sanitized;
    }
}
