using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CSweet.Agent.SDK;

namespace CSweet.Agent.ChiefFinancialOfficer;

public sealed partial class FinancialOfficer
{
    private const string Setup = "In Approvals → Bank accounts, the CEO can connect SimpleFIN, select business cash accounts and grant the appointed CFO access. Never paste a token or bank credentials in chat.";

    [GeneratedRegex(@"\b(bank|banking|simplefin|balances?|cash(?:flow)?|burn|runway|liquidity|transactions?|deposits?|withdrawals?|outflows?|inflows?|expenses?|vendors?|payees?|p&l|profit and loss|income statement|business insights|financial health|financial reports?|business reports?|tax prep|money (?:in|out)|13[- ]week forecast|spending breakdown)\b", RegexOptions.IgnoreCase)]
    private static partial Regex BankIntent();

    private static string? BankPeriod(string text)
    {
        var lower = text.ToLowerInvariant();
        if (lower.Contains("last month") || lower.Contains("previous month")) return "last month";
        if (lower.Contains("this month") || lower.Contains("month to date")) return "this month";
        if (Regex.IsMatch(lower, @"\b(year|quarter|ytd|months|weeks|since|between|\d{4})\b")) return null;
        var range = Regex.Match(lower, @"\b(\d+)[ -]days?\b");
        if (range.Success) return range.Groups[1].Value is "7" or "30" or "60" ? range.Groups[1].Value : null;
        return "30";
    }

    private sealed record Account(string Key, string Name, string Currency, decimal Balance, decimal? Available, DateTimeOffset AsOf);
    private sealed record Entry(string Account, DateTimeOffset Posted, decimal Amount, string Description, string? Reference = null);
    private sealed record Page(string Status, Guid Revision, DateTimeOffset SyncedAt, DateTimeOffset Since,
        Account[] Accounts, Entry[] Entries, int? NextOffset);

    private sealed record Contacts(Guid[] ExecutiveIds, Guid? OfficerId, Guid? ReviewerId);

    private static async Task<string> ReviewAsync(string text, Guid sender, Guid self, Guid chat, DateTimeOffset now,
        AgentRuntimeContext c, CancellationToken ct)
    {
        const string denied = "No authorized finance evidence request.";
        if (text.Split(' ') is not ["finance.evidence.v1", var request, var who, var y] ||
            !Guid.TryParseExact(request, "N", out var ticket) || ticket == Guid.Empty ||
            !Guid.TryParseExact(who, "N", out var owner) || !int.TryParse(y, out var year) ||
            year < 2000 || year > now.Year) return denied;
        var access = await c.Platform.InvokeAsync<object, Contacts>(PlatformCapabilities.FinanceProfileRead, new { financeContacts = true }, ct);
        if (access.OfficerId != self || access.ReviewerId != sender || !access.ExecutiveIds.Contains(owner)) return denied;
        var id = Guid.Empty;
        await BankReportAsync("", true, chat, owner, $"review:{sender:N}:{ticket:N}", now, c, ct, year, value => id = value);
        await c.Platform.Communication.SendDirectAgentMessageAsync(sender,
            $"finance.evidence.ready.v1 {ticket:N} {owner:N} {year} {id:N}", $"cfo-offer:{sender:N}:{ticket:N}", ct);
        return id == Guid.Empty ? "No matching bank evidence available." : "Sent a report reference for separate document review.";
    }

    private static async Task<string> BankReportAsync(string period, bool document, Guid chat, Guid executive,
        string key, DateTimeOffset now, AgentRuntimeContext c, CancellationToken ct,
        int? evidenceYear = null, Action<Guid>? created = null, Guid? expected = null, string? reference = null)
    {
        Page? first = null;
        List<Entry> entries = [];
        try
        {
            while (true)
            {
                var request = new Dictionary<string, object> { ["bankActivity"] = true, ["offset"] = entries.Count };
                if ((first?.Revision ?? expected) is Guid pinned) request["revision"] = pinned;
                var page = await c.Platform.InvokeAsync<object, Page>(PlatformCapabilities.FinanceProfileRead, request, ct);
                if (page?.Accounts is not { Length: > 0 })
                    return (page?.Status ?? "Update Headquarters to enable bank reports.") + " " + Setup;
                first ??= page;
                if (first.Revision != page.Revision || expected != null && page.Revision != expected || page.Entries == null ||
                    page.Entries.Length > 100 || entries.Count + page.Entries.Length > 50000)
                    return "Bank access or data changed during the read. Please request a new report.";
                entries.AddRange(page.Entries);
                if (page.NextOffset == null) break;
                if (entries.Count >= 50000 || page.Entries.Length == 0 || page.NextOffset != entries.Count)
                    return "The complete transaction list was unavailable. Check Bank accounts in Approvals before using any totals.";
            }
        }
        catch (PlatformCapabilityException)
        {
            return "Bank data is unavailable. Check your Headquarters version and account grants. " + Setup;
        }
        if (reference != null)
        {
            var matches = entries.Where(x => x.Reference == reference).ToArray();
            if (matches is not [var row] || row.Posted < first.Since || row.Posted >= first.SyncedAt ||
                first.Accounts.Where(x => x.Key == row.Account).ToArray() is not [var account] ||
                !Regex.IsMatch(account.Currency, "^[A-Z]{3}$"))
                return "This posting is unavailable in the current grant. Check Finance and select it again.";
            var repeats = entries.Count(x => x.Account == row.Account && x.Description == row.Description && x.Amount == row.Amount);
            var movement = row.Amount < 0 ? "outflow" : row.Amount > 0 ? "inflow" : "zero movement";
            return FormattableString.Invariant($"{row.Posted:u} · {row.Amount:N2} {account.Currency} · {movement}. ") +
                $"I found {repeats} posting(s) with this description and amount on this account in the synced window. " +
                "Check the receipt and whether this is a transfer before classifying it. No changes were made.";
        }
        string report;
        if (evidenceYear is int year)
        {
            var start = new DateTimeOffset(year, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var end = start.AddYears(1);
            if (first.Since > start) start = first.Since;
            if (first.SyncedAt < end) end = first.SyncedAt;
            if (start >= end) return "No overlap.";
            var lines = new StringBuilder($"## Cash evidence for {year}\n{start:yyyy-MM-dd HH:mm} to {end:yyyy-MM-dd HH:mm} (UTC)\n");
            lines.AppendLine($"SimpleFIN · synced {first.SyncedAt:u} · {first.Status}");
            foreach (var group in first.Accounts.GroupBy(a => a.Currency))
            {
                var keys = group.Select(a => a.Key).ToHashSet();
                var current = entries.Where(e => keys.Contains(e.Account) && e.Posted >= start && e.Posted < end).ToArray();
                var received = current.Where(x => x.Amount > 0).Sum(x => x.Amount);
                var paid = -current.Where(x => x.Amount < 0).Sum(x => x.Amount);
                string Money(decimal n) => n.ToString("#,0.00##########", CultureInfo.InvariantCulture) + " " + group.Key;
                lines.AppendLine($"{current.Length} posted · In {Money(received)} · Out {Money(paid)} · **Net {Money(received - paid)}**");
            }
            report = lines + "Partial cash evidence only. End excluded. Reconcile to the annual ledger before use.";
        }
        else
        {
            var calendar = await c.Platform.Calendar.ReadAsync(new(now.AddDays(-1), now.AddDays(1)), ct);
            report = CashSummary(first, entries, period, now, TimeZoneInfo.FindSystemTimeZoneById(calendar.TimeZoneId), document);
        }
        if (!document) return report;
        var artifact = await c.Platform.Artifacts.CreateAsync(new("Bank activity and cash flow", report,
            "Report", $"cfo-bank:{key}", OriginConversationId: chat, StewardOrganizationUserId: executive), ct);
        created?.Invoke(artifact.Id);
        return $"[Open the bank report](/organizations/{c.BusinessId}/documents?artifact={artifact.Id})";
    }

    private static string Label(string value) =>
        Regex.Replace(value, @"[^\p{L}\p{N} &'.,()/\-]", " ").Trim();

    private static string CashSummary(Page page, List<Entry> entries, string period, DateTimeOffset now, TimeZoneInfo zone, bool detail)
    {
        DateTimeOffset Local(DateTime date) => new(TimeZoneInfo.ConvertTimeToUtc(date, zone));
        var date = TimeZoneInfo.ConvertTime(now, zone).Date;
        var month = new DateTime(date.Year, date.Month, 1);
        var end = period == "last month" ? Local(month) : page.SyncedAt;
        var start = period switch
        {
            "last month" => Local(month.AddMonths(-1)),
            "this month" => Local(month),
            _ => end.AddDays(-int.Parse(period, CultureInfo.InvariantCulture))
        };
        var days = (decimal)(end - start).TotalDays;
        if (days <= 0 || end > page.SyncedAt || start < page.Since)
            return "This period is outside the synced window. Check the latest sync in Approvals → Bank accounts.";
        var prior = start - (end - start);
        var result = new StringBuilder("## Bank activity and cash flow\n");
        result.AppendLine($"{TimeZoneInfo.ConvertTime(start, zone):yyyy-MM-dd HH:mm} to {TimeZoneInfo.ConvertTime(end, zone):yyyy-MM-dd HH:mm} ({zone.Id})");
        result.AppendLine($"SimpleFIN · synced {page.SyncedAt:u} · {page.Status}");
        var stale = now - page.SyncedAt > TimeSpan.FromHours(36);
        if (stale) result.AppendLine("**Stale feed.** Check the connection in Approvals.");
        foreach (var group in page.Accounts.GroupBy(a => a.Currency))
        {
            string Money(decimal n) => n.ToString("#,0.00##########", CultureInfo.InvariantCulture) + " " + group.Key;
            string Estimate(decimal n) => Money(decimal.Round(n, 2));
            var keys = group.Select(a => a.Key).ToHashSet();
            var rows = entries.Where(e => keys.Contains(e.Account) && e.Posted < end).ToArray();
            var current = rows.Where(e => e.Posted >= start).ToArray();
            var total = group.Sum(a => a.Balance);
            result.AppendLine($"\n### {group.Key} · latest balances {Money(total)}");
            foreach (var a in group)
                result.AppendLine($"- {Label(a.Name)} · {Money(a.Balance)} · available {(a.Available is decimal n ? Money(n) : "unreported")} · {a.AsOf:u}");

            var old = group.Any(a => now - a.AsOf > TimeSpan.FromHours(48));
            if (old) result.AppendLine("**Stale balance.** At least one account is over two days old.");
            var inflow = current.Where(x => x.Amount > 0).Sum(x => x.Amount);
            var expenses = current.Where(x => x.Amount < 0).ToArray();
            var outflow = -expenses.Sum(x => x.Amount);
            var net = inflow - outflow;
            result.AppendLine($"\n{current.Length} posted · In {Money(inflow)} · Out {Money(outflow)} · **Net {Money(net)}**");
            if (prior >= page.Since)
            {
                var earlier = rows.Where(e => e.Posted >= prior && e.Posted < start).ToArray();
                var previous = earlier.Sum(e => e.Amount);
                result.AppendLine($"Net change vs prior {days:0.#} days is {Money(net - previous)} (prior net {Money(previous)}).");
                var inflowChange = inflow - earlier.Where(x => x.Amount > 0).Sum(x => x.Amount);
                var outflowChange = outflow + earlier.Where(x => x.Amount < 0).Sum(x => x.Amount);
                result.AppendLine($"Receipts changed by {Money(inflowChange)} and payments by {Money(outflowChange)}.");
                if (outflowChange > 0 && outflowChange > inflowChange)
                    result.AppendLine("Payments grew faster than receipts. Check the largest debits for one-off purchases or transfers before reducing recurring costs.");
            }
            if (stale || old || page.Status != "Connected" || days < 7 || current.Length == 0)
                result.AppendLine("Runway withheld. Verify feed completeness and at least seven days of activity.");
            else
            {
                if (net < 0)
                {
                    var burn = -net * 30 / days;
                    var runway = Math.Max(0, total) / burn;
                    result.AppendLine($"Net burn {Estimate(burn)} per 30 days. Estimated runway at that pace is {runway:0.0} months using the latest balance.");
                }
                else result.AppendLine("No net burn in these postings. Check upcoming obligations before committing surplus cash.");
                var projected = total + net * 91 / days;
                result.AppendLine($"\n**13-week cash projection** · {Estimate(projected)}. This scenario assumes the period's average daily net flow continues from the latest balance. It excludes payment timing and new commitments.");
                if (detail)
                {
                    result.AppendLine("\nWeek | Projected closing balance\n---|---:");
                    for (int week = 1; week <= 13; week++)
                        result.AppendLine($"{week} | {Estimate(total + net * (week * 7) / days)}");
                }
                if (projected < 0 || total < 0)
                    result.AppendLine("\n**Potential cash shortfall.** Review upcoming payroll, collections and discretionary payments before committing more cash.");
            }

            if (expenses.Length > 0)
            {
                result.AppendLine("\nLargest outflows by bank description");
                foreach (var item in expenses.GroupBy(x => x.Description, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new { g.Key, Total = -g.Sum(e => e.Amount), Count = g.Count() })
                    .OrderByDescending(x => x.Total).Take(detail ? 10 : 3))
                    result.AppendLine($"- {Label(item.Key)} · {Money(item.Total)} ({item.Total / outflow:P0}, {item.Count} posted)");
            }
            if (detail)
            {
                result.AppendLine("\n#### Posted transactions for review\nDate | Account | Description | Amount\n---|---|---|---:");
                var names = group.ToDictionary(a => a.Key, a => Label(a.Name));
                foreach (var e in current.OrderByDescending(e => e.Posted).Take(100))
                    result.AppendLine($"{TimeZoneInfo.ConvertTime(e.Posted, zone):yyyy-MM-dd} | {names[e.Account]} | {Label(e.Description)} | {Money(e.Amount)}");
                if (current.Length > 100) result.AppendLine("\nShowing the latest 100. Export the full feed from Approvals.");
            }
        }
        result.AppendLine("\nBank postings can include transfers, borrowing and owner activity. Reconcile both sides and verify categories against receipts before treating cash movements as revenue or expenses. A P&L or balance sheet needs reviewed books.");
        result.Append("For the transaction CSV, open Approvals → Bank accounts.");
        if (!detail && result.Length > 7000) return "This report is too large for chat. Request a cash flow document.";
        return result.ToString();
    }
}
