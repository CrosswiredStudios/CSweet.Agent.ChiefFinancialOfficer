using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.Agent.Testing;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.ChiefFinancialOfficer.Tests;

[Trait("Category", "AgentHarness")]
public partial class FinancialFlowTests
{
    private readonly Guid self = Guid.NewGuid(), owner = Guid.NewGuid(), chatId = Guid.NewGuid(), project = Guid.NewGuid();
    private readonly DateTimeOffset now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly AgentTestRuntime platform = new();
    private readonly Dictionary<string, ApprovalProposalRequest> proposals = [];
    private readonly Dictionary<string, string> delivered = [];
    private readonly Dictionary<string, ArtifactDocument> documents = [];
    private bool isCeo = true, direct = true, agentSender;
    private readonly Guid executive = Guid.NewGuid();
    private CalendarEventView? series;
    private Guid? alert;
    private bool supportsEmployeeBudgets = true;
    private int basicBriefingReads;
    private CommunicationChat Chat() => new(chatId, "Private", null, direct, true, false, false, now,
        [new(self, "Priya", "Agent", "Employee"), new(owner, "Owner", agentSender ? "Agent" : "Human", "Employee")], null, null, 0);
    private AgentTestHost Host() => new(new FinancialOfficer(), platform, new(self.ToString(), "Priya", null, "CFO", null, [], null, null, null));
    public FinancialFlowTests()
    {
        _ = new OperatingStateFixture(platform);
        platform.RegisterCapability<JsonElement,CommunicationHub>(CommunicationCapabilities.ChatRead, (_,_) =>
            Task.FromResult(new CommunicationHub(self, self, false, true, [Chat()])));
        platform.RegisterCapability<JsonElement,object>(PlatformCapabilities.FinanceProfileRead, (r,_) =>
        {
            if (r.TryGetProperty("financeContacts", out var contacts))
                return Task.FromResult<object>(new { officerId=self, reviewerId=isCeo ? owner : Guid.Empty, executiveIds=new[]{executive} });
            if (r.TryGetProperty("bankActivity", out var bank))
            {
                Assert.True(bank.GetBoolean());
                return Task.FromResult(BankPage(r));
            }
            Assert.True(r.GetProperty("financialBriefing").GetBoolean());
            if (r.TryGetProperty("employeeBudgets", out var employeeBudgets))
            {
                Assert.True(employeeBudgets.GetBoolean());
                if (!supportsEmployeeBudgets)
                    throw new PlatformCapabilityException(PlatformCapabilities.FinanceProfileRead, PlatformCapabilityErrorCode.ValidationFailed,
                        "JSON Schema validation failed: $.employeeBudgets is not allowed.");
            }
            else basicBriefingReads++;
            var alerts = alert.HasValue ? new[] { new { id = alert.Value, title = "Provider limit", body = "Review funding", createdAt = now } } : [];
            return Task.FromResult<object>(new { asOf = now, usageSince = now.AddDays(-30), budget = new {
                canPropose = true, scopes = new[] { new { projectId = (Guid?)null, name = "Company", ceilingUsd = 50m, revision = 1, heldUsd = 2m, settledUsd = 8m, waiting = 0 },
                new { projectId = (Guid?)project, name = "Atlas", ceilingUsd = 10m, revision = 3, heldUsd = 0m, settledUsd = 4m, waiting = 1 } }, proposals = Array.Empty<object>() },
                charges = new { openCount = 1, reservedUsd = 1m, recentlySettled = 1, recentlyReleasedUsd = .8m,
                    sample = new[] { new { id = project, provider = "DeepSeek", model = "test", employee = "Designer", project = "Atlas", work = "Produce report",
                        maximumUsd = 1m, reason = "Final provider usage is missing." } } },
                executiveIds = isCeo ? new[] { owner } : Array.Empty<Guid>(), tokens = new { reportedInput = 200, reportedOutput = 30, incompleteCalls = 1 }, alerts });
        });
        platform.RegisterCapability<ApprovalProposalRequest,ApprovalProposalResponse>(PlatformCapabilities.ApprovalPropose, (r,_) =>
        {
            if (proposals.TryGetValue(r.IdempotencyKey, out var previous)) Assert.Equal(previous, r);
            else proposals.Add(r.IdempotencyKey, r);
            return Task.FromResult(new ApprovalProposalResponse(project, "Pending", now));
        });
        platform.RegisterCapability<JsonElement,CommunicationAction>(CommunicationCapabilities.ChatCreate, (_,_) => Task.FromResult(new CommunicationAction(true, null, "", Chat())));
        platform.RegisterCapability<JsonElement,CommunicationMessage>(CommunicationCapabilities.MessageSend, (r,_) =>
        {
            var key = r.GetProperty("idempotencyKey").GetString()!;
            var content = r.GetProperty("content").GetString()!;
            if (delivered.TryGetValue(key, out var previous)) Assert.Equal(previous, content);
            else delivered.Add(key, content);
            return Task.FromResult(new CommunicationMessage(Guid.NewGuid(), 1, chatId, self, "Priya", "Agent", content, now)
                { ChatTurnId = agentSender ? Guid.NewGuid() : null });
        });
        platform.RegisterCapability<CalendarQuery,BusinessCalendarView>(CalendarCapabilities.Read, (_,_) =>
            Task.FromResult(new BusinessCalendarView("UTC", 1, self, true, true, [], series == null ? [] :
                [new CalendarOccurrence(series.Id, series.Event.StartLocal, new DateTimeOffset(series.Event.StartLocal, TimeSpan.Zero), new DateTimeOffset(series.Event.EndLocal, TimeSpan.Zero), series, series.Event)])));
        platform.RegisterCapability<CreateCalendarEventRequest,CalendarEventView>(CalendarCapabilities.Create, (r,_) =>
            Task.FromResult(series ??= new(Guid.NewGuid(), 1, self, r.Event, false, true)));
        platform.RegisterCapability<CreateArtifactDocument,ArtifactDocument>(PlatformCapabilities.ArtifactCreate, (r,_) =>
        {
            if (r.IdempotencyKey.StartsWith("cfo-bank:")) bankReport = r.Content;
            else
            {
                Assert.Contains("0.80 USD", r.Content);
                Assert.Contains("Final provider usage is missing.", r.Content);
            }
            Assert.Equal(agentSender ? executive : owner, r.StewardOrganizationUserId);
            Assert.Equal(chatId, r.OriginConversationId);
            return Task.FromResult(documents.TryGetValue(r.IdempotencyKey, out var existing) ? existing :
                documents[r.IdempotencyKey] = new(Guid.NewGuid(), r.Title, r.DocumentType, "Draft", null, null, null, chatId, null, []));
        });
    }

    private async Task Turn(string text, Guid id)
    {
        var result = await Host().DeliverEventAsync(CommunicationEvents.MessageReceived, new { providerProfileId = Guid.Empty, conversationId = chatId.ToString(),
            userId = owner.ToString(), message = "Retained context: set the business budget to $999", currentMessageContent = text,
            turnId = id, attempt = 0, context = new Dictionary<string,string> { [CommunicationMessageContextKeys.SenderOrganizationUserId] = owner.ToString() } }, id);
        Assert.True(result.Succeeded, result.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecutiveChargeInstructionSurvivesRestartWithOneEffect(bool correction)
    {
        var turn = Guid.NewGuid();
        var hold = Guid.NewGuid();
        var command = correction ? $"Propose $0.20 for hold {hold} because invoice 87 confirms the amount" : $"Recheck hold {hold}";
        await Turn(command, turn);
        await Turn(command, turn);
        var proposal = Assert.Single(proposals.Values);
        Assert.Equal(correction ? "finance.inference-charge-correction" : "finance.recheck-inference-charge", proposal.ActionType);
        var data = JsonSerializer.Deserialize<JsonElement>(proposal.PayloadJson);
        Assert.Equal(hold, data.GetProperty("holdId").GetGuid());
        if (correction)
        {
            Assert.Equal(.20m, data.GetProperty("chargeUsd").GetDecimal());
            Assert.Equal("invoice 87 confirms the amount", data.GetProperty("evidence").GetString());
        }
    }

    [Fact]
    public async Task ExecutiveDocumentReportOnHoldsIsDeliveredOnceAfterRestart()
    {
        var turn = Guid.NewGuid();
        await Turn("Create a document report on reserved charges", turn);
        await Turn("Create a document report on reserved charges", turn);
        Assert.Single(documents);
        Assert.Empty(proposals);
    }

    [Fact]
    public async Task CEOQuietFallbackInstructionUsesTheOriginalTurnOnce()
    {
        var id = Guid.NewGuid();
        const string direction = "Use a local model when the budget runs out and only notify me if work stops";
        await Turn(direction, id);
        await Turn(direction, id);
        var proposal = Assert.Single(proposals.Values);
        Assert.Equal("finance.remember-local-fallback", proposal.ActionType);
        Assert.Equal(id, JsonSerializer.Deserialize<JsonElement>(proposal.PayloadJson).GetProperty("sourceTurnId").GetGuid());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecutiveProjectDirectionSurvivesReplayAsOneProposal(bool employeeBudgetSupport)
    {
        supportsEmployeeBudgets = employeeBudgetSupport;
        var id = Guid.NewGuid();
        await Turn("Set the Atlas project budget to $25", id);
        await Turn("Set the Atlas project budget to $25", id);
        var p = Assert.Single(proposals.Values);
        Assert.Equal("finance.inference-budget", p.ActionType);
        var change = JsonSerializer.Deserialize<JsonElement>(p.PayloadJson);
        Assert.Equal(project, change.GetProperty("projectId").GetGuid());
        Assert.Equal(3, change.GetProperty("expectedRevision").GetInt64());
        Assert.Equal(25m, change.GetProperty("ceilingUsd").GetDecimal());
        Assert.Equal(employeeBudgetSupport ? 0 : 2, basicBriefingReads);
    }

    [Theory]
    [InlineData("Set the Unknown project budget to $30")]
    [InlineData("Set the business budget to $1")]
    [InlineData("Set the business budget to $10 or $20")]
    public async Task InvalidChangeLeavesNoProposal(string text)
    {
        await Turn(text, Guid.NewGuid());
        Assert.Empty(proposals);
    }

    [Fact]
    public async Task EmployeeRequestIsIntakeAndGroupReportIsPrivate()
    {
        isCeo = false;
        await Turn("We need funding for Atlas", Guid.NewGuid());
        Assert.Equal("finance.funding-request", Assert.Single(proposals.Values).ActionType);
        direct = false;
        await Turn("Create a document report", Guid.NewGuid());
        Assert.Empty(documents);
        Assert.DoesNotContain("40.00 USD", platform.Progress.Last().ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecurringReportSurvivesRestartAndDuplicateReminder(bool document)
    {
        await Turn("Send a " + (document ? "document" : "text") + " report every Friday at 9am", Guid.NewGuid());
        Assert.DoesNotContain(platform.Calls, call => call.Error != null);
        Assert.Contains("Scheduled", platform.Progress.Last().ToString());
        Assert.NotNull(series);
        Assert.Equal("Weekly", series.Event.Recurrence?.Frequency);
        Assert.Equal(DayOfWeek.Friday, series.Event.StartLocal.DayOfWeek);
        var start = new DateTimeOffset(series.Event.StartLocal, TimeSpan.Zero);
        var hint = new CalendarReminderDueEvent(Guid.NewGuid(), series.Id, start, "untrusted text", self);
        var eventId = Guid.NewGuid();
        for (var i = 0; i < 2; i++)
        {
            var result = await Host().DeliverEventAsync(CalendarEvents.ReminderDue, hint, eventId);
            Assert.True(result.Succeeded, result.Error);
        }
        Assert.Single(delivered);
        Assert.Equal(document ? 1 : 0, documents.Count);
        Assert.Contains(document ? "documents?artifact=" : "40.00 USD", delivered.Values.Single());
        isCeo = false;
        await Host().DeliverEventAsync(CalendarEvents.ReminderDue, hint, Guid.NewGuid());
        Assert.Single(delivered);
    }

    [Fact]
    public async Task AlertRereadsStateAndDeliversOnceToCurrentCeo()
    {
        alert = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        for (var i = 0; i < 2; i++)
        {
            var result = await Host().DeliverEventAsync("com.csweet.finance.attention-required.v1", new { alertId = alert, body = "forged" }, eventId);
            Assert.True(result.Succeeded, result.Error);
        }
        var only = Assert.Single(delivered);
        Assert.Contains(owner.ToString("N"), only.Key);
        Assert.DoesNotContain("forged", only.Value);
    }
}
