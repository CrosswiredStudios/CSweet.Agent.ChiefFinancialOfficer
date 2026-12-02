using System.Globalization;

namespace CSweet.Agent.ChiefFinancialOfficer;

internal sealed record Position(Guid? ProjectId, string Name, decimal CeilingUsd, long Revision, decimal HeldUsd, decimal SettledUsd, int Waiting,
    Guid? EmployeeId = null, bool Monthly = false, bool HasLimit = true);
internal sealed record FallbackRule(Guid? EmployeeId, string Mode, bool NotifyOnSwitch);
internal sealed record Review(Guid Id, Guid? ProjectId, decimal ProposedUsd, string Status);
internal sealed record Budget(bool CanPropose, IReadOnlyList<Position> Scopes, IReadOnlyList<Review> Proposals);
internal sealed record ChargeHold(Guid Id, string Provider, string Model, string? Employee, string? Project, string? Work, decimal MaximumUsd, string Reason);
internal sealed record ChargeSummary(int OpenCount, decimal ReservedUsd, int RecentlySettled, decimal RecentlyReleasedUsd, IReadOnlyList<ChargeHold> Sample);
internal sealed record TokenUsage(long ReportedInput, long ReportedOutput, int IncompleteCalls);
internal sealed record Alert(Guid Id, string Title, string Body, DateTimeOffset CreatedAt);
internal sealed record Briefing(DateTimeOffset AsOf, DateTimeOffset UsageSince, Budget Budget, IReadOnlyList<Guid> ExecutiveIds,
    TokenUsage Tokens, IReadOnlyList<Alert> Alerts)
{
    public IReadOnlyList<FallbackRule> FallbackInstructions { get; init; } = [];
    public ChargeSummary? Charges { get; init; }
    internal string Instructions()
    {
        var lines = new List<string>();
        if (!FallbackInstructions.Any(x => x.EmployeeId == null)) lines.Add("Business fallback — pause and review funding.");
        foreach (var rule in FallbackInstructions)
        {
            var scope = rule.EmployeeId.HasValue ? Budget.Scopes.FirstOrDefault(x => x.EmployeeId == rule.EmployeeId)?.Name ?? "Employee" : "Business";
            var action = rule.Mode switch { "Local" => "use the selected local model", "Cfo" => "let the CFO choose a compatible local model", "Inherit" => "follow the business instruction", _ => "pause and review funding" };
            var alerts = rule.Mode is "Local" or "Cfo" ? rule.NotifyOnSwitch ? ", report switches" : ", report exceptions only" : "";
            lines.Add($"{scope} fallback — {action}{alerts}.");
        }
        return string.Join("\n", lines);
    }

    internal static string Money(decimal amount) => amount.ToString("0.00####", CultureInfo.InvariantCulture) + " USD";

    internal string Report()
    {
        var lines = new List<string> { $"Inference budget report · {AsOf:yyyy-MM-dd HH:mm} UTC" };
        foreach (var s in Budget.Scopes)
        {
            var available = s.CeilingUsd - s.SettledUsd - s.HeldUsd;
            var scope = s.EmployeeId.HasValue ? "Employee" : s.ProjectId.HasValue ? "Project" : "Business";
            var balance = s.HasLimit ? $"{Money(available)} available of {Money(s.CeilingUsd)} ({(s.Monthly ? "monthly UTC" : "lifetime")})" : "uses the business and project limits";
            lines.Add($"{scope} — {s.Name}: {balance}. " +
                $"{Money(s.SettledUsd)} spent, {Money(s.HeldUsd)} held. {s.Waiting} waiting.");
        }
        lines.Add($"Provider-reported usage since {UsageSince:yyyy-MM-dd}: {Tokens.ReportedInput:N0} input tokens and {Tokens.ReportedOutput:N0} output tokens. " +
            $"{Tokens.IncompleteCalls} calls have incomplete usage.");
        if (Budget.Proposals.Count > 0) lines.Add($"{Budget.Proposals.Count} budget change(s) await a decision in Approvals.");
        if (Budget.Scopes.Any(x => x.Waiting > 0)) lines.Add("Review the business and affected project together. Each must cover the next paid call before waiting work can resume.");
        if (Charges is { } charges)
        {
            lines.Add($"{charges.OpenCount} open reservations hold {Money(charges.ReservedUsd)}. Since {UsageSince:yyyy-MM-dd}, {charges.RecentlySettled} settled charges released {Money(charges.RecentlyReleasedUsd)}.");
            foreach (var hold in charges.Sample)
                lines.Add($"{hold.Provider} · {hold.Model} · {hold.Employee ?? "Unassigned"} · {hold.Project ?? "Business overhead"} · {hold.Work ?? "No linked task"}. Reserved {Money(hold.MaximumUsd)}. {hold.Reason} Hold {hold.Id}.");
        }
        lines.Add(Instructions());
        return string.Join("\n\n", lines);
    }
}
