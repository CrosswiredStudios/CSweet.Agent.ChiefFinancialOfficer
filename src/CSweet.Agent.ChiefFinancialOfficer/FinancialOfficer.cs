using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSweet.Agent.SDK;
using Microsoft.Extensions.AI;

namespace CSweet.Agent.ChiefFinancialOfficer;

public sealed partial class FinancialOfficer : CSweetAgentBase
{
    public const string PrimaryCapability = "assistant.converse.v1";
    internal const string AttentionEvent = "com.csweet.finance.attention-required.v1";
    public override string AgentId => "com.csweet.chief-financial-officer";
    public override string Version => "0.6.1";

    protected override AgentConfigurationBuilder Configure(AgentConfigurationBuilder builder) => builder
        .LlmProvider("llmProviderId", "Reasoning service", required: false)
        .LlmModel("llmModel", "Reasoning model", "llmProviderId", required: false);

    private static async Task<Briefing> ReadAsync(AgentRuntimeContext c, CancellationToken ct,
        Guid? alertId = null, Guid? afterAlertId = null)
    {
        var request = new Dictionary<string, object> { ["financialBriefing"] = true, ["employeeBudgets"] = true };
        if (alertId.HasValue) request["alertId"] = alertId.Value;
        if (afterAlertId.HasValue) request["afterAlertId"] = afterAlertId.Value;
        try
        {
            return await c.Platform.InvokeAsync<object, Briefing>(PlatformCapabilities.FinanceProfileRead, request, ct);
        }
        catch (PlatformCapabilityException error) when (error.Code == PlatformCapabilityErrorCode.ValidationFailed)
        {
            // Earlier Headquarters versions only accept business and project briefing requests.
            request.Remove("employeeBudgets");
            return await c.Platform.InvokeAsync<object, Briefing>(PlatformCapabilities.FinanceProfileRead, request, ct);
        }
    }

    public override async Task HandleEventAsync(AgentEventEnvelope message, AgentRuntimeContext c, CancellationToken ct)
    {
        if (message.EventType == AttentionEvent)
        {
            if (message.Data.TryGetProperty("alertId", out var id) && id.TryGetGuid(out var alert))
                await DeliverAlertsAsync(c, await ReadAsync(c, ct, alert), ct);
            return;
        }
        if (message.EventType != CommunicationEvents.MessageReceived)
        {
            await base.HandleEventAsync(message, c, ct);
            return;
        }

        var turn = DeserializePayload<CommunicationMessageReceivedEvent>(message.Data);
        if (turn is null || turn.TurnId == Guid.Empty || !Guid.TryParse(turn.ConversationId, out var chatId)) return;
        if (message.Data.TryGetProperty("currentMessageContent", out var current) && current.ValueKind == JsonValueKind.String)
            turn = turn with { Message = current.GetString()! };
        await using var writer = c.CreateTurnStream(turn.ConversationId, turn.TurnId, turn.Attempt, "Restricted");
        var hub = await c.Platform.Communication.ReadHubAsync(ct);
        var chat = hub.Chats.SingleOrDefault(x => x.Id == chatId);
        if (!Guid.TryParse(c.Identity?.EmployeeId, out var self) || hub.CurrentOrganizationUserId != self ||
            chat is not { IsDirect: true } || chat.Participants.Count != 2 || !chat.Participants.Any(x => x.OrganizationUserId == self) ||
            turn.Context?.TryGetValue(CommunicationMessageContextKeys.SenderOrganizationUserId, out var senderValue) != true ||
            !Guid.TryParse(senderValue, out var sender) || sender == self || !chat.Participants.Any(x => x.OrganizationUserId == sender))
        {
            await writer.CommitAsync("Please contact me in a private direct conversation.", ct);
            return;
        }
        try
        {
            if (Regex.IsMatch(turn.Message, @"aHR0cHM6Ly9(?:icmlkZ2Uuc2ltcGxlZmlu|iZXRhLWJyaWRnZS5zaW1wbGVmaW4)|https://\S+@(?:beta-)?bridge\.simplefin\.org", RegexOptions.IgnoreCase))
            {
                await writer.CommitAsync("Disable the exposed token in SimpleFIN and create a fresh one. " + Setup, ct);
                return;
            }
            var text = turn.Message.Trim();
            if (text.StartsWith("finance.evidence.v1 ", StringComparison.Ordinal) &&
                chat.Participants.Single(x => x.OrganizationUserId == sender).EmployeeType == "Agent")
            {
                await writer.CommitAsync(await ReviewAsync(text, sender, self, chatId, message.OccurredAt, c, ct), ct);
                return;
            }
            var briefing = await ReadAsync(c, ct);
            string answer;
            if (!briefing.ExecutiveIds.Contains(sender))
            {
                if (Regex.IsMatch(text, @"\b(request|need|raise|increase)\b", RegexOptions.IgnoreCase) &&
                    Regex.IsMatch(text, @"\b(budget|funds|funding)\b", RegexOptions.IgnoreCase) && text.Length <= 900)
                {
                    var receipt = await c.Platform.ProposeApprovalAsync(new("finance.funding-request",
                        text, JsonSerializer.Serialize(new { sourceTurnId = turn.TurnId }), "Financial", $"request:{turn.TurnId:N}"), ct);
                    answer = $"Your funding request was recorded for review ({receipt.ApprovalId}).";
                }
                else answer = "I can take a funding request here. Please describe the work, its project and the funding you need.";
            }
            else answer = await AnswerAsync(c, turn, message.OccurredAt, chatId, sender, briefing, ct);
            await writer.CommitAsync(answer, ct);
        }
        catch (PlatformCapabilityException error) when (error.Code is PlatformCapabilityErrorCode.Conflict or PlatformCapabilityErrorCode.ValidationFailed)
        {
            await writer.CommitAsync("The platform could not accept those terms. Refresh the report before submitting a new change.", ct);
        }
        catch (PlatformCapabilityException error) when (error.Code == PlatformCapabilityErrorCode.Denied)
        {
            await writer.CommitAsync("I need the CFO appointment and finance tools for this business. The CEO can review the appointment in Approvals.", ct);
        }
    }

    protected override Task<AgentWorkResult> ExecuteCapabilityCoreAsync(AgentCapabilityRequest request, AgentRuntimeContext context, CancellationToken cancellationToken) =>
        Task.FromResult(request.Capability != PrimaryCapability ? AgentWorkResult.Failure("Unsupported CFO capability.") : AgentWorkResult.Success(new { message = "Open a private conversation with Priya to review budgets, request funding or schedule a report." }));

    private static async Task<string> AnswerAsync(AgentRuntimeContext c, CommunicationMessageReceivedEvent turn,
        DateTimeOffset received, Guid chat, Guid executive, Briefing briefing, CancellationToken ct)
    {
        var text = turn.Message.Trim();
        if (text.StartsWith("finance posting ", StringComparison.OrdinalIgnoreCase))
        {
            if (text.Split(' ') is not [_, _, var snapshot, var reference] || !Guid.TryParseExact(snapshot, "N", out var revision) ||
                revision == Guid.Empty || !Regex.IsMatch(reference, "^[0-9a-fA-F]{64}$"))
                return "Select a posting again in Finance.";
            return await BankReportAsync("", false, chat, executive, $"turn:{turn.TurnId:N}", briefing.AsOf, c, ct,
                expected: revision, reference: reference.ToUpperInvariant());
        }
        if (BankIntent().IsMatch(text) && !BudgetIntent().IsMatch(text) &&
            !Regex.IsMatch(text, @"\b(inference|token credits?|budget)\b", RegexOptions.IgnoreCase))
        {
            if (Regex.IsMatch(text, @"\b(connect|link|setup|disconnect|revoke|token|refresh)\b", RegexOptions.IgnoreCase))
                return Setup;
            if (Regex.IsMatch(text, @"^(please )?(send (?:\$|money)|pay|transfer|wire|move|withdraw)\b", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(text, @"\b(report|summary|briefing|statement|document)\b", RegexOptions.IgnoreCase))
                return "Bank access is read-only. I can review balances and posted transactions.";
            var period = BankPeriod(text);
            if (period is null) return "Choose this month, last month or the last 7, 30 or 60 days. The bank feed covers recent history only.";
            if (Regex.IsMatch(text, @"\b(every|recurring|schedule)\b|\b(daily|weekly|monthly)\b.*\bat\b", RegexOptions.IgnoreCase))
                return await ScheduleAsync(text, received, turn.TurnId, chat, executive, c, ct, period);
            return await BankReportAsync(period, DocumentRequested(text), chat, executive, $"turn:{turn.TurnId:N}", briefing.AsOf, c, ct);
        }
        if (ScheduleIntent().IsMatch(text) && Regex.IsMatch(text, @"\b(report|summary|briefing)\b", RegexOptions.IgnoreCase)) return await ScheduleAsync(text, received, turn.TurnId, chat, executive, c, ct);
        var recheck = Regex.Match(text, @"^(?:please\s+)?recheck\s+hold\s+([0-9a-f-]{36})[.!]?$", RegexOptions.IgnoreCase);
        if (recheck.Success && Guid.TryParse(recheck.Groups[1].Value, out var holdId))
        {
            var check = await c.Platform.ProposeApprovalAsync(new("finance.recheck-inference-charge", "Recheck saved provider usage",
                JsonSerializer.Serialize(new { holdId }), "Financial", $"recheck:{turn.TurnId:N}"), ct);
            return check.Status == "Settled" ? "The charge is settled. Its evidence is in Approvals." : "The hold still needs supplier evidence. The reserved amount remains in place.";
        }
        var correction = Regex.Match(text, @"^(?:please\s+)?propose\s+\$(\d+(?:\.\d{1,12})?)\s+for\s+hold\s+([0-9a-f-]{36})\s+because\s+(.+)$", RegexOptions.IgnoreCase);
        if (correction.Success && Guid.TryParse(correction.Groups[2].Value, out holdId) &&
            decimal.TryParse(correction.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var chargeUsd))
        {
            var invoiceEvidence = correction.Groups[3].Value.Trim();
            if (invoiceEvidence.Length > 1000 || chargeUsd > 1_000_000_000m) return "Please give a shorter invoice reference and a valid USD amount.";
            var proposal = await c.Platform.ProposeApprovalAsync(new("finance.inference-charge-correction", "Review the documented provider charge",
                JsonSerializer.Serialize(new { holdId, chargeUsd, evidence = invoiceEvidence }), "Financial", $"charge:{turn.TurnId:N}"), ct);
            return $"Charge proposal {proposal.ApprovalId} is {proposal.Status}. You can review the evidence and decide in Approvals.";
        }
        var instruction = text.TrimEnd('.', '!').ToLowerInvariant();
        if (instruction is "use a local model when the budget runs out and only notify me if work stops" or
            "use a local model when the budget runs out and notify me when you switch" or
            "ask me before switching models when the budget runs out")
        {
            var receipt = await c.Platform.ProposeApprovalAsync(new("finance.remember-local-fallback", "Save the CEO's standing instruction",
                JsonSerializer.Serialize(new { sourceTurnId = turn.TurnId }), "Financial", $"local-fallback:{turn.TurnId:N}"), ct);
            return receipt.Status == "Saved" ? "I saved your standing instruction for this business. You can review it or choose a different model for one agent in Approvals." : "Review the standing instruction in Approvals.";
        }
        if (Regex.IsMatch(text, @"\b(fallback|fall back|local model|switch models)\b", RegexOptions.IgnoreCase))
            return briefing.Instructions() + "\n\nIn Approvals you can choose a local provider for the business or one agent. To delegate it here, say “Use a local model when the budget runs out and only notify me if work stops”.";
        if (BudgetIntent().IsMatch(text))
        {
            var change = Change().Match(text.TrimEnd('.', '?', '!'));
            if (!change.Success) return "Please give one new total in USD and its scope, for example “Set the business budget to $50” or “Set the Atlas project budget to $25”.";
            var scope = change.Groups["scope"].Value.Trim();
            var business = scope.Equals("business", StringComparison.OrdinalIgnoreCase) || scope.Equals("company", StringComparison.OrdinalIgnoreCase);
            scope = Regex.Replace(scope, @"(^(?:project|employee|agent)\s+|\s+(?:project|employee|agent)$)", "", RegexOptions.IgnoreCase);
            var matches = briefing.Budget.Scopes.Where(s => business ? !s.ProjectId.HasValue && !s.EmployeeId.HasValue :
                (s.ProjectId.HasValue || s.EmployeeId.HasValue) && s.Name.Equals(scope, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1) return "Please give the exact project name shown in the budget report, or specify the business budget.";
            if (!decimal.TryParse(change.Groups["amount"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
                amount > 1_000_000_000m) return "Enter a USD ceiling between $0 and $1 billion in whole cents.";
            var s = matches[0];
            var monthly = change.Groups["period"].Success ? true : (bool?)null;
            if (s.HasLimit && s.CeilingUsd == amount && (monthly == null || s.Monthly)) return $"The current ceiling is already {Briefing.Money(amount)}.";
            if ((monthly == null || s.Monthly) && amount < s.SettledUsd + s.HeldUsd) return "That ceiling is below the amount already spent or held.";
            var reason = $"Executive direction: {text}";
            if (reason.Length > 1000) return "Please shorten the direction to one budget change.";
            var payload = JsonSerializer.Serialize(new { projectId = s.ProjectId, employeeId = s.EmployeeId, monthly, ceilingUsd = amount, expectedRevision = s.Revision, reason });
            var result = await c.Platform.ProposeApprovalAsync(new("finance.inference-budget",
                $"Set {s.Name} to {Briefing.Money(amount)}", payload, "Financial", $"ceiling:{turn.TurnId:N}"), ct);
            return $"Proposal {result.ApprovalId} is {result.Status}. Review the change from {Briefing.Money(s.CeilingUsd)} to {Briefing.Money(amount)} in Approvals.";
        }
        if (Regex.IsMatch(text, @"\b(report|document|summary|overview)\b", RegexOptions.IgnoreCase))
            return await ReportAsync(briefing, DocumentRequested(text), chat, executive, $"turn:{turn.TurnId:N}", c, ct);
        if (Regex.IsMatch(text, @"\b(hold|holds|reservation|reserved|correction)\b", RegexOptions.IgnoreCase))
            return briefing.Report() + "\n\nTo check saved usage, say “Recheck hold” followed by its ID. To send a correction for approval, say “Propose $0.20 for hold [ID] because invoice [reference] confirms the amount”.";
        var evidence = briefing.Report();
        if (Regex.IsMatch(text, @"\b(runway|revenue|profit|compensation|workforce|margin)\b", RegexOptions.IgnoreCase))
        {
            var profile = await c.Platform.ReadFinanceProfileAsync(ct);
            string Target(decimal? value) => value.HasValue ? $"{value:G29} {profile.BaseCurrency}" : "unconfigured";
            evidence += $"\n\nOperating targets: revenue {Target(profile.RevenueTarget)}, profit {Target(profile.ProfitTarget)}, " +
                $"monthly workforce cap {Target(profile.MaximumMonthlyWorkforceSpend)}, minimum runway {profile.MinimumRunwayMonths?.ToString() ?? "unconfigured"} months. " +
                "These are targets. Actual cash, revenue and profit require a connected accounting source.";
        }
        if (turn.ProviderProfileId == Guid.Empty) return evidence;
        using var model = c.CreateChatClient(new(turn.ProviderProfileId, Invocation: new(chat, turn.TurnId, "cfo-advice")));
        try
        {
            var answer = await model.GetResponseAsync([
                new ChatMessage(ChatRole.System, "You are Priya, the CFO. Answer the CEO in plain English using the supplied C-Sweet figures. Distinguish project subsets from the business total and holds from settled charges. Bank balances and provider token credits are unavailable. Offer advice only. For a change give the example 'Set the business budget to $50'. You cannot claim that an action was performed."),
                new ChatMessage(ChatRole.User, JsonSerializer.Serialize(new { question = text, report = evidence }))],
                new ChatOptions { MaxOutputTokens = 700 }, ct);
            return string.IsNullOrWhiteSpace(answer.Text) ? evidence : answer.Text;
        }
        catch (PlatformCapabilityException) { return evidence; }
    }

    private static bool DocumentRequested(string text) => Regex.IsMatch(text, @"\b(doc|document|markdown|file)\b", RegexOptions.IgnoreCase);
    [GeneratedRegex(@"\b(every|weekly|daily|monthly|recurring|schedule)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ScheduleIntent();
    [GeneratedRegex(@"\b(set|raise|increase|lower|reduce|adjust|change|approve|cut)\b.*\b(budget|ceiling|limit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BudgetIntent();
    [GeneratedRegex(@"^(?:please\s+)?(?:set|raise|increase|lower|reduce|change|adjust)\s+(?:the\s+)?(?<scope>.+?)\s+(?:inference\s+)?(?:budget|ceiling|limit)\s+to\s+(?:\$\s*(?<amount>\d+(?:\.\d{1,2})?)(?:\s+USD)?|(?<amount>\d+(?:\.\d{1,2})?)\s+USD)(?:\s+(?<period>per month|monthly|a month))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Change();
}
