using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;

namespace CSweet.Agent.ChiefFinancialOfficer.Tests;

public partial class FinancialFlowTests
{
    private int bankReads;
    private string? bankReport;
    private string status = "Connected";
    private readonly Guid revision = Guid.NewGuid();
    private object BankPage(JsonElement request)
    {
        bankReads++;
        int offset = request.GetProperty("offset").GetInt32();
        Assert.True(offset is 0 or 2);
        if (offset == 2) Assert.Equal(revision, request.GetProperty("revision").GetGuid());
        if (status == "Disconnected") return new { status, accounts = new object[0], entries = new object[0] };
        object Item(string account, int day, decimal amount, string description) =>
            new { account, posted = now.AddDays(-day), amount, description, reference = new string(description == "Payroll" ? 'A' : 'B', 64) };
        return new
        {
            status, revision, syncedAt = now, since = now.AddDays(-89),
            accounts = new[] {
                new { key = "a", name = "Checking", currency = "USD", balance = 400m, available = 350m, asOf = now },
                new { key = "b", name = "Savings", currency = "EUR", balance = 12m, available = 10m, asOf = now }
            },
            entries = offset == 0 ? new[] { Item("a", 1, 300, "Payout"), Item("b", 1, -40, "Rent") } :
                new[] { Item("a", 2, -500, "Payroll"), Item("a", 40, -100, "Utilities") },
            nextOffset = offset == 0 ? 2 : (int?)null
        };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinancePostingRequiresTheSelectedSnapshotAndGrant(bool current)
    {
        var snapshot = current ? revision : Guid.NewGuid();
        await Turn($"finance posting {snapshot:N} {new string('A', 64)}", Guid.NewGuid());
        Assert.Equal(current ? 2 : 1, bankReads);
        var reply = platform.Progress.Last().ToString();
        if (current) Assert.Contains("-500.00 USD", reply);
        else Assert.DoesNotContain("500.00", reply);
        Assert.DoesNotContain("Payroll", reply);
        Assert.Empty(documents);
        Assert.Empty(proposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvidenceRequiresCurrentReviewerAndReturnsOneBoundedReport(bool granted)
    {
        agentSender = true;
        isCeo = granted;
        var id = Guid.NewGuid();
        var text = $"finance.evidence.v1 {id:N} {executive:N} 2026";
        await Turn(text, id);
        await Turn(text, id);
        if (!granted)
        {
            Assert.Equal(0, bankReads);
            Assert.Empty(delivered);
            return;
        }
        var doc = Assert.Single(documents.Values);
        Assert.Equal($"finance.evidence.ready.v1 {id:N} {executive:N} 2026 {doc.Id:N}", Assert.Single(delivered.Values));
        Assert.Contains("600.00 USD", bankReport);
        Assert.DoesNotContain("Payroll", bankReport);
    }

    [Fact]
    public async Task PrivateCashReportUsesEveryPageAndSeparatesCurrencies()
    {
        var id = Guid.NewGuid();
        await Turn("Create a cash flow report document", id);
        Assert.Equal(2, bankReads);
        Assert.Contains("-200.00 USD", bankReport);
        Assert.Contains("-40.00 EUR", bankReport);
        Assert.Contains("350.00 USD", bankReport);
        Assert.Contains("Payroll", bankReport);
        Assert.Contains("2.0 months", bankReport);
        Assert.Contains("prior", bankReport);
        await Turn("Create a cash flow report document", id);
        Assert.Single(documents);
        Assert.Empty(proposals);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task BankReadsRequireDirectExecutiveChat(bool ceo, bool privateChat)
    {
        isCeo = ceo;
        direct = privateChat;
        await Turn("Bank balance document", Guid.NewGuid());
        Assert.Equal(0, bankReads);
        Assert.Empty(documents);
    }

    [Theory]
    [InlineData("Disconnected", "Approvals")]
    [InlineData("Partial", "Partial")]
    public async Task UnavailableOrPartialBankFeedCannotPromiseRunway(string state, string warning)
    {
        status = state;
        await Turn("What is our cash runway?", Guid.NewGuid());
        var reply = platform.Progress.Last().ToString();
        Assert.Contains(warning, reply);
        Assert.DoesNotContain("2.0 months", reply);
    }

    [Fact]
    public async Task PastedSetupCredentialIsNeverForwarded()
    {
        var token = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("https://bridge.simplefin.org/simplefin/claim/TEST"));
        await Turn(token, Guid.NewGuid());
        Assert.Contains("Disable", platform.Progress.Last().ToString());
        Assert.DoesNotContain(token, platform.Progress.Last().ToString());
        Assert.Equal(0, bankReads);
    }

    [Fact]
    public async Task ForecastLinksCashMovementToSpendingAndFlagsNearTermShortfall()
    {
        await Turn("Create a 13-week cash forecast document", Guid.NewGuid());
        Assert.Single(documents);
        Assert.Contains("13-week", bankReport);
        Assert.Contains("-206.67 USD", bankReport);
        Assert.Contains("Payroll", bankReport);
        Assert.Contains("500.00 USD", bankReport);
        Assert.Contains("assumes", bankReport);
    }

    [Fact]
    public async Task LastMonthExpenseReviewUsesCalendarAndDoesNotCreateSchedule()
    {
        await Turn("Monthly expense report for last month as a document", Guid.NewGuid());
        Assert.Single(documents);
        Assert.Contains("2026-11-01", bankReport);
        Assert.Contains("Payroll", bankReport);
        Assert.DoesNotContain("Utilities", bankReport);
        Assert.Null(series);
    }

    [Theory]
    [InlineData("Show the bank report for the last 180 days")]
    [InlineData("Connect SimpleFIN to the bank")]
    [InlineData("Pay payroll from the bank")]
    public async Task UnsupportedPeriodSetupOrPaymentNeverReadsMoney(string message)
    {
        await Turn(message, Guid.NewGuid());
        Assert.Equal(0, bankReads);
        Assert.Empty(proposals);
        Assert.Empty(documents);
    }

    [Fact]
    public async Task ScheduledCashReportResumesOnceAndRechecksAuthority()
    {
        await Turn("Send a bank report every Friday at 9am", Guid.NewGuid());
        Assert.NotNull(series);
        var hint = new CalendarReminderDueEvent(Guid.NewGuid(), series.Id, new DateTimeOffset(series.Event.StartLocal, TimeSpan.Zero), "forged", self);
        var id = Guid.NewGuid();
        for (int i = 0; i < 2; i++)
        {
            var result = await Host().DeliverEventAsync(CalendarEvents.ReminderDue, hint, id);
            Assert.True(result.Succeeded, result.Error);
        }
        Assert.Contains("-200.00 USD", Assert.Single(delivered.Values));
        isCeo = false;
        await Host().DeliverEventAsync(CalendarEvents.ReminderDue, hint, id);
        Assert.Single(delivered);
        Assert.Equal(2, bankReads);
    }
}
