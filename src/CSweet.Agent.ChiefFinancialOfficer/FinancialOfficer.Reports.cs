using System.Globalization;
using System.Text.RegularExpressions;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.ChiefFinancialOfficer;

public sealed partial class FinancialOfficer
{
    private sealed record InboxCursor(Guid LastAlertId);
    private sealed record DeliveryReceipt(string Content);
    private sealed record ReportSubscription(Guid ChatId, Guid Executive, bool Document, string? BankPeriod = null);

    private static async Task<string> ReportAsync(Briefing briefing, bool document, Guid chat,
        Guid executive, string key, AgentRuntimeContext c, CancellationToken ct)
    {
        var report = briefing.Report();
        if (!document) return report;
        var artifact = await c.Platform.Artifacts.CreateAsync(new("Inference budget report", report,
            "Report", $"cfo-report:{key}", OriginConversationId: chat, StewardOrganizationUserId: executive), ct);
        return $"[Open the inference budget report](/organizations/{c.BusinessId}/documents?artifact={artifact.Id})";
    }

    private static async Task<string> ScheduleAsync(string text, DateTimeOffset received, Guid turn,
        Guid chat, Guid executive, AgentRuntimeContext c, CancellationToken ct, string? bankPeriod = null)
    {
        if (bankPeriod != null) text = Regex.Replace(text, @"\blast (?:month|\d+ days)\b", "", RegexOptions.IgnoreCase);
        var recurrence = Regex.Matches(text, @"\b(daily|weekly|monthly|every (?:day|week|month|monday|tuesday|wednesday|thursday|friday|saturday|sunday))\b", RegexOptions.IgnoreCase);
        var time = Regex.Match(text, @"\bat\s+(?<hour>\d{1,2})(?::(?<minute>[0-5]\d))?\s*(?<half>am|pm)?\b", RegexOptions.IgnoreCase);
        if (recurrence.Count != 1 || !time.Success || Regex.IsMatch(text, @"\b(cancel|stop|delete|except|until|starting|from|on the|last|second|third|first|UTC|GMT|EST|PST|EDT|PDT)\b", RegexOptions.IgnoreCase))
            return "Tell me the frequency and time in the business time zone, for example “Send a document report every Friday at 9am”. You can edit the series in Calendar.";
        var hour = int.Parse(time.Groups["hour"].Value, CultureInfo.InvariantCulture);
        var half = time.Groups["half"].Value.ToLowerInvariant();
        if (hour > 23 || (half.Length > 0 && hour is < 1 or > 12)) return "Please enter a valid local time, such as 9am or 14:30.";
        if (half.Length > 0) hour = hour % 12 + (half == "pm" ? 12 : 0);
        var minute = time.Groups["minute"].Success ? int.Parse(time.Groups["minute"].Value, CultureInfo.InvariantCulture) : 0;
        var calendar = await c.Platform.Calendar.ReadAsync(new(received.AddDays(-1), received.AddDays(1)), ct);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(calendar.TimeZoneId);
        var localNow = TimeZoneInfo.ConvertTime(received, zone).DateTime;
        var local = localNow.Date.AddHours(hour).AddMinutes(minute);
        var cadence = recurrence[0].Value.ToLowerInvariant();
        var day = Regex.Match(text, @"\b(monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b", RegexOptions.IgnoreCase);
        var frequency = cadence is "monthly" or "every month" ? "Monthly" : cadence is "daily" or "every day" ? "Daily" : "Weekly";
        if (day.Success)
        {
            if (frequency != "Weekly" || Regex.Matches(text, @"\b(monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b", RegexOptions.IgnoreCase).Count > 1)
                return "Choose one weekday for each weekly report.";
            var weekday = Enum.Parse<DayOfWeek>(day.Value, true);
            local = local.AddDays(((int)weekday - (int)local.DayOfWeek + 7) % 7);
        }
        if (local <= localNow) local = frequency switch { "Monthly" => local.AddMonths(1), "Weekly" => local.AddDays(7), _ => local.AddDays(1) };
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) return "That time falls on a clock change. Please choose a different local time.";
        var doc = DocumentRequested(text);
        var title = bankPeriod == null ? "Inference budget report" : "Bank activity report";
        var series = await c.Platform.Calendar.CreateAsync(new(new(title, local, local.AddMinutes(5),
            calendar.TimeZoneId, ReminderMinutes: [0], Recurrence: new(frequency)), $"cfo-schedule:{turn:N}"), ct);
        var stateKey = $"cfo.report.{series.Id:N}";
        await c.Platform.WriteOperatingStateAsync(new WriteAgentOperatingStateRequest<ReportSubscription>(stateKey,
            "cfo.report", 1, "Active", new Dictionary<string, string>(), [], turn.ToString("N"), [], Guid.Empty,
            new(chat, executive, doc, bankPeriod), null, stateKey + ":create"), ct);
        return $"Scheduled a {frequency.ToLowerInvariant()} {(doc ? "document" : "text")} report starting {local:yyyy-MM-dd HH:mm} ({calendar.TimeZoneId}).";
    }

    public override async Task HandleCalendarReminderAsync(CalendarReminderDueEvent reminder, AgentRuntimeContext c, CancellationToken ct)
    {
        if (!Guid.TryParse(c.Identity?.EmployeeId, out var self) || reminder.RecipientOrganizationUserId != self ||
            reminder.EventId == Guid.Empty || reminder.Start.Year is < 2 or > 9998) return;
        var state = await c.Platform.ReadOperatingStateAsync<ReportSubscription>($"cfo.report.{reminder.EventId:N}", ct);
        if (state is null) return;
        var calendar = await c.Platform.Calendar.ReadAsync(new(reminder.Start.AddDays(-1), reminder.Start.AddDays(1)), ct);
        if (!calendar.Occurrences.Any(x => x.EventId == reminder.EventId && x.Start == reminder.Start &&
            !x.Series.Cancelled && x.Series.OwnerOrganizationUserId == self)) return;
        var s = state.Payload;
        var briefing = await ReadAsync(c, ct);
        if (!briefing.ExecutiveIds.Contains(s.Executive)) return;
        var hub = await c.Platform.Communication.ReadHubAsync(ct);
        if (hub.CurrentOrganizationUserId != self || !hub.Chats.Any(x => x.Id == s.ChatId && x.IsDirect &&
            x.Participants.Count == 2 && x.Participants.Any(p => p.OrganizationUserId == self) &&
            x.Participants.Any(p => p.OrganizationUserId == s.Executive))) return;
        var key = $"{reminder.EventId:N}:{reminder.Start.UtcTicks}";
        var receiptKey = $"cfo.delivery.{key.Replace(':', '.')}";
        var receipt = await c.Platform.ReadOperatingStateAsync<DeliveryReceipt>(receiptKey, ct);
        if (s.BankPeriod != null)
        {
            if (receipt != null) return;
            var report = await BankReportAsync(s.BankPeriod, s.Document, s.ChatId, s.Executive, key, briefing.AsOf, c, ct);
            // The platform deduplicates sends across the send/receipt crash window. Keep bank
            // content out of operating state and recheck live access on any unfinished attempt.
            await c.Platform.Communication.SendMessageAsync(s.ChatId, report, $"cfo-deliver:{key}", ct);
            await c.Platform.WriteOperatingStateAsync(new WriteAgentOperatingStateRequest<DeliveryReceipt>(receiptKey,
                "cfo.delivery", 1, "Active", new Dictionary<string, string>(), [], reminder.EventId.ToString("N"), [],
                Guid.Empty, new("Sent"), null, receiptKey), ct);
            return;
        }
        if (receipt == null)
        {
            var body = await ReportAsync(briefing, s.Document, s.ChatId, s.Executive, key, c, ct);
            receipt = await c.Platform.WriteOperatingStateAsync(new WriteAgentOperatingStateRequest<DeliveryReceipt>(receiptKey,
                "cfo.delivery", 1, "Active", new Dictionary<string, string>(), [], reminder.EventId.ToString("N"), [],
                Guid.Empty, new(body), null, receiptKey), ct);
        }
        var result = receipt.Payload.Content;
        await c.Platform.Communication.SendMessageAsync(s.ChatId, result, $"cfo-deliver:{key}", ct);
    }

    public override async Task HandleAttentionReviewAsync(AgentAttentionReviewContext review, AgentRuntimeContext c, CancellationToken ct)
    {
        const string key = "cfo.alerts.cursor";
        var cursor = await c.Platform.ReadOperatingStateAsync<InboxCursor>(key, ct);
        var briefing = await ReadAsync(c, ct, afterAlertId: cursor?.Payload.LastAlertId);
        if (briefing.Alerts.Count == 0 || briefing.ExecutiveIds.Count == 0) return;
        await DeliverAlertsAsync(c, briefing, ct);
        var last = briefing.Alerts[^1].Id;
        await c.Platform.WriteOperatingStateAsync(new WriteAgentOperatingStateRequest<InboxCursor>(key,
            "cfo.alerts", 1, "Active", new Dictionary<string, string>(), [], last.ToString("N"), [], Guid.Empty,
            new(last), cursor?.Revision, $"cursor:{last:N}"), ct);
    }

    private static async Task DeliverAlertsAsync(AgentRuntimeContext c, Briefing briefing, CancellationToken ct)
    {
        foreach (var alert in briefing.Alerts)
        {
            foreach (var executive in briefing.ExecutiveIds)
                await c.Platform.Communication.SendDirectMessageAsync(executive, $"{alert.Title}\n\n{alert.Body}\n\nReview in Approvals.",
                    $"cfo-alert:{alert.Id:N}:{executive:N}", ct);
        }
    }
}
