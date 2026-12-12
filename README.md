# Priya Raman · Chief Financial Officer

Hire Priya through the agent catalog and appoint her as CFO in the business's Approvals screen. Her access follows that business's grants and financial leadership assignment.

## Test a bank connection

1. Use Headquarters with the ProtectedBankFeed migration, updated API, agent host and UI. With Finance, select a shared posting and choose Explain this posting to review it privately. Reload after snapshot changes. Install the published 0.6.0 release using Installed Agents. The connector runs in Headquarters. No separate plugin is required.
2. As the human CEO, open **Approvals → Bank accounts**. For a trial, use the disposable token from the [SimpleFIN developer guide](https://beta-bridge.simplefin.org/info/developers). For your business, [create a setup token](https://bridge.simplefin.org/simplefin/create). Only use a feed dedicated to this business. Enter the token once in the password field. Keep credentials out of chat.
3. Select **Connect SimpleFIN**. Check the account names and currencies. Pick only business cash accounts, set optional low-balance thresholds in each account's currency, then choose **Share selected with Priya**. Leave loans and credit cards unchecked. A single Bridge connection can contain several banks. Headquarters encrypts the credential and the most recent snapshot of the entire feed. Priya can read only the saved selection.
4. In a private CEO chat, try “Show our cash flow for the last 30 days”, “Create a 13-week cash forecast document”, “Show last month's expense report” or “Send a bank report every Friday at 9am”. Reports default to 30 days. Other windows include 7 and 60 days, this month and last month. Calendar months use the business calendar time zone. A document adds a weekly projection and up to 100 recent transactions per currency. In Approvals, **Export saved selection to CSV** includes the entire synced period for receipt and category review.
5. **Remove CFO access** by unchecking all accounts and saving. **Confirm disconnect** removes the local credential and snapshot. Also disable the token in Bridge. Existing chat history, exported files and documents remain subject to their usual access and retention rules.

The bank feed refreshes daily and requests the most recent 89 days. Actual history depends on the institution. If a claim fails, disable that token and create a fresh one. A stale report shows the last sync. For a revoked connection, disconnect locally before connecting again. If a grant changes during a report, request it again.

Figures use posted transactions only. Totals are separate by currency. Inflows and outflows include transfers, loans and owner activity. Match these and check receipts before classifying revenue and expenses. A formal profit-and-loss statement or balance sheet requires reviewed books. The projection extrapolates daily net flow from the latest reported balance. Compare against expected payment dates and obligations before relying on it. Forecasts are withheld for stale or partial data, no activity or periods under seven days.

## Financial evidence for a second agent

The CEO can select one additional read-only reviewer in **Approvals → Bank accounts**. Saving shares the selected accounts with that agent. Clear the reviewer and save to stop future reads. Existing reports and document grants have their own lifecycle.

An authorized reviewer can request a calendar year's available evidence through `finance.evidence.v1`. Priya checks the current CFO, reviewer and human CEO before creating a CEO-stewarded report. The report shows the UTC overlap with the synced window, posting counts and currency totals. The response contains only a document reference, or an empty reference when no evidence is available. The reviewer still needs a document read grant. Reconcile the full year separately.

## Budget conversations

In a private CEO conversation, try “Show my budget report”, “Set the business budget to $50”, “Set the Atlas project budget to $25”, or “Send a document report every Friday at 9am”. Approve or decline a proposal in Approvals. Employees can send Priya a private funding request. Reports cover inference commitments, settled spend, waiting work and provider-reported usage. Reports use the business calendar time zone. Edit or cancel report series in Calendar.

Ask “Show a report of reserved charges” to see which work is holding funds. Say “Recheck hold [ID]” to check saved evidence, or “Propose $0.20 for hold [ID] because invoice 87 confirms the amount” to send a correction for CEO approval.

Run `dotnet test` from the repository root. Publish the agent project for linux-x64, then run `python scripts/pack-csab.py pack --manifest csweet-plugin.json --publish-dir publish --os linux --arch x64 --out cfo.csab`. Publish the reviewed release through the standard Installed Agents update flow.
