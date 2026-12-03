# Lavari

Lavari is an interior design business application for managing clients, jobs,
product sourcing, mood boards, time tracking, forecasts, quotes, invoices and
procurement.

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)

TickerQ 10.4.0 and EF Core 10.0.15 are intentionally pinned: the documented
license and EF Core 11 compatibility blocker prevents safely upgrading either
dependency until the scheduler decision is resolved.

## Running locally

On Windows, run `run.bat` from the repository root. It starts the Aspire AppHost:

```powershell
dotnet run --project src\Lavari.AppHost\Lavari.AppHost.csproj
```

Development startup seeds three sample clients with 1, 2 and 6 folders,
respectively; the first two have one job per folder, and the third has four.
Legacy duplicate sample clients are soft-deleted with their audit history kept.

Use **Suppliers** to maintain global addresses, multiple contacts and their
details, website links and notes. Open a supplier and choose **Link product**
to associate existing catalog products; linking does not replace a product's
existing supplier name or URL. Deleting a supplier preserves these links for
restoration. An administrator must grant the Suppliers module separately to
existing non-Full Access roles; linking also requires Product Catalog Alter.
New products, and unlinked products whose source URL is changed, are linked
automatically when the URL matches exactly one active supplier's website host
and path and the editor can read suppliers.
Use **Find URL matches** to review and link older, unlinked products. Matches
can be ambiguous on shared websites, so check the URLs before linking. You
can link individual matches or confirm linking all matches shown on a page.
Do not store supplier credentials, access tokens or session information in
supplier details. The supplier migration rebuilds the SQLite Products table;
back up the database first and follow the migration recovery plan if interrupted.

For receipt capture, open **Procurement & Receipts → Capture / Upload Receipt
→ Open camera** and allow camera access. Use HTTPS when testing from a
phone over the network: plain HTTP to a LAN address does not allow browser
camera access. You can still choose an existing photo.

### Chrome and Microsoft Edge supplier companion

The same unpacked extension works in both Chromium-based browsers:

- **Chrome:** open `chrome://extensions`, enable **Developer mode**, and
  select **Load unpacked**.
- **Microsoft Edge:** open `edge://extensions`, enable **Developer mode**,
  and select **Load unpacked**.

Choose the repository's `extension` directory and pin the companion to the
toolbar. Set the fixed Lavari origin in `extension/config.js` before loading
the extension; it defaults to `https://lavari.com.au`. For local development,
change it to the HTTPS origin used by your local Lavari host. The extension
requests site access for that configured origin. Its full workspace stays
hidden until **Continue to Lavari** verifies an authenticated session in the
same browser profile. If needed, sign in on the opened Lavari tab and return
to continue. The companion uses Lavari's existing session and never receives
your password.

Select a client and job. On a supplier page, open the companion and choose
**Capture visible page HTML**. It snapshots rendered page content from the
current browser tab (including the signed-in view), excluding hidden content,
scripts, arbitrary form values and credentials; only visibly selected product
options (such as size, material or frame) are included. It does not send browser
cookies or credentials. Review the captured HTML and URL, remove any private or
unrelated information, then confirm before processing. Sensitive URL query parameters
and fragments are stripped while ordinary product/variant parameters are
retained; add product-specific requirements separately.
Review the suggested fields, then explicitly add the line item. Alternatively,
enter or paste the fields manually without processing or a prompt. Saving
requires the job Modify lock and the relevant permissions. If another editor
holds the job, retry after they finish. An interrupted save may have succeeded;
check the job before retrying.

The companion keeps unsaved drafts in the browser's session storage until the
browser session ends or the draft is discarded. Chrome and Edge keep separate
sessions and drafts. Avoid shared browser profiles for confidential drafts.
It uses the user's saved Lavari colors when the account appearance permission
is available; otherwise it uses the system theme. **Open in window** provides
more space while editing.

When Gemini is available to the signed-in user, select **Use Gemini to extract
product details**, optionally provide a prompt, and separately confirm consent
to send the captured page content and prompt to Google. The API returns a review-only
draft; suggestions fill only empty fields (and the default zero RRP), so check
all values and the currency before saving. Without Gemini access, processing
uses local heuristic suggestions. Manual entry remains available either way.
SKU is kept in its own line-item field; selected product options and
prompt-specific fields remain editable attributes.

Supplier capture is also available under **Product Catalog → Capture
Supplier Page** in Lavari. Captured drafts do not automatically become job
line items.
Page text is optional: when omitted, Lavari makes one bounded request to the
provided public HTTP(S) product page, without cookies, sign-in or redirects.
If the supplier blocks automated access, paste up to 16,000 characters of
selected text instead. Raw page content is not stored as a separate field;
extracted suggestions can still contain portions of it. Local parsing produces
heuristic suggestions, not AI results. Prompt-based Gemini requests fail
closed unless the provider and budget are configured and the user explicitly
consents to sending the fetched or pasted content. Extraction is awaited
directly in the authenticated API request; it does not use a scheduled task.

Users with supplier-capture and catalog permissions can review a pending
draft, edit its proposed product fields, and accept it into the global catalog.
Acceptance creates the product and approves the draft atomically. Catalog
products can be edited with concurrency checks and assigned to a job as a
separate, locked job line item. Supplier image URLs are retained as references
only; Lavari does not fetch or display them. Upload an image through the Media
Library after reviewing usage rights.

The codebase registers Gemini text and image-provider adapters sharing a
transport. Supplier extraction calls the provider asynchronously within the
API request, with user and service-principal authorization checks, explicit
provider consent, audited spend reservations and a review-only result. It
does not use TickerQ. The providers resolve only when
`Lavari:Integrations:Gemini:Enabled` is true and an API key is configured
through a secret provider. The status endpoint reports readiness, and the
supplier UI requires separate consent before selected content can be sent to
Google. The transport applies a 30-second limit to the entire provider
request, including reading its response. The governed assistant below
implements business-data chat and reviewed job/item proposals. AI image
editing is not yet implemented; it needs a separate permission-aware workflow
and review, and image edits must retain
the original through the private image storage pipeline. The database has an
audited source-image link for future derived assets, but no workflow creates
or exposes AI edits yet. Image
browsing, file reads and mood-board exports require access to linked records;
derived assets remain hidden until their source ancestry can be authorized.
If an image upload fails after database persistence starts, its private files
are retained because the commit outcome may be uncertain. Operators must
verify that files are unreferenced before removing any resulting orphans.

The supplier parser can suggest flexible identifiers and image URLs present
in the selected text. It rejects URLs containing credentials, fragments or
credential-like query parameters; benign image transformation query
parameters are permitted. Image URLs are inert references and are never
fetched. All suggestions remain untrusted and require review.

An internal grounded-chat generator can use caller-supplied excerpts and map
validated citation numbers back to caller-owned record references. It is not
connected to authorized retrieval or used by an application workflow; citation
numbers do not establish that an answer is factually correct. Authorization,
consent, response-time rechecks and the controls above remain required.
An internal job-draft generator likewise returns only reviewable text
suggestions; it does not select business records or create a job.

The supplier-AI reservation ledger records estimates and token usage without
recording prompts in audit history. Its UTC-daily limits use the application variables
`Ai.SpendCurrency`, `Ai.DailyLimitCents`, `Ai.UserDailyLimitCents`,
`Ai.UserDailyRequests` and `Ai.ReservationCents`; absent or invalid settings
deny reservations. Cancelled requests still count toward the request quota.
Once execution starts, the full estimate remains reserved, including on an
ambiguous failure. This does not yet cap provider charges: reviewed,
model-specific worst-case pricing and execution safeguards are still required.
Missing variables are seeded from `Lavari:AiBudget` in
`appsettings.json` (AUD 150/day globally, AUD 150/user/day, up to 150
requests/user, and AUD 1 reserved per request). Existing application-variable
values are never overwritten by configuration defaults. These reservation limits do not cap
actual Gemini billing. To enable Gemini locally, set
`Lavari:Integrations:Gemini:Enabled` to `true` and store the API key with
`dotnet user-secrets set "Lavari:Integrations:Gemini:ApiKey" "<key>" --project src\Lavari.Web`.

## Gemini assistant and Agent Controller

The authenticated global FAB opens a persistent chat on every business page.
Its visible page/record context is optional, and a question can concern another
job. Consent explicitly covers sending the question, authorized business
context and reviewed knowledge to Google. Responses use validated JSON blocks
for text, verified links, live item rows/cards, details, clarification forms
and reviewed action plans. The model cannot render HTML or invent record data.
Historical prose can be stale; cards are hydrated from current records.

The assistant can propose creating a job, adding/updating a job item, changing
procurement indicators, and transferring a partial quantity. For example,
moving ten of twenty fake flowers to a new Job 2 creates the job and copied
item atomically after approval, leaving ten on Job 1. It preserves item
details and optionally procurement indicators, never orders, payments,
receipts, quote exclusions or issued financial status.

The **Agent Controller** shows runs, usage, correlation IDs, tool/action
traces, failures and reviewed guidance. Approvals have 15-minute previews
and enforce live permissions, concurrency and exclusive job edit leases.
Revert first shows a compensation preview; it appends history rather than
erasing it and refuses unsafe drift or later dependencies. Corrections and
failures can become inactive guidance drafts which staff explicitly review
and activate. The model cannot teach itself new permissions or policy.

To configure locally:

1. Apply normal startup migrations/seeding using a backed-up database.
2. Enable `Lavari:Integrations:Gemini:Enabled`, configure the API key using
   user secrets as above, and select a reviewed Gemini function-calling model
   using `Lavari:Agent:Model`. No model is selected by default.
3. Review the `Agent.*` application variables: defaults reserve AUD 1/run
   against AUD 10/day globally, AUD 5/user/day and 30 requests/user/day.
   Reservations remain charged after cancellation/failure. They are estimates,
   **not a cap on Google's bill**; review model pricing and provider controls.
4. Explicitly grant staff `agent_assistant` and LLM Administration Read,
   plus each required business module. Assistant Read enables chat; Alter
   enables plan approval/rejection. Grant `agent_governance` separately for
   controller Read, reviewed guidance/reversion Alter and guidance Delete.
   Reverts also need Assistant Alter and the appropriate underlying
   Alter/Delete grants. Ordinary roles do not acquire these grants silently.
5. Set `Lavari:Agent:Enabled` to `true` and restart the host to start its
   bounded, single-host durable worker. It does not depend on TickerQ.

The additive seed creates a bounded named service role, not Full Access;
current user and service grants are intersected for every operation. Keys,
prompts and provider payloads are not written to diagnostic/audit snapshots.
Conversation and plan payloads are private database data and still need
deployment backup, access and retention controls. Hiding a conversation or
guidance soft-deletes it; it does not erase history.

The tool registry has MCP-compatible definitions at `/api/agent/tools`, but
there is **no external MCP transport or arbitrary tool-execution endpoint**.
Gmail mutations, purchasing, billing, timers, document ingestion and AI image
editing are deliberately not agent tools.

Focused verification (fake model, real temporary SQLite, no Google calls):

```powershell
dotnet test tests\Lavari.IntegrationTests\Lavari.IntegrationTests.csproj --filter "FullyQualifiedName~AgentWorkflowTests|FullyQualifiedName~AgentToolRegistryTests|FullyQualifiedName~GeminiAgentModelProviderTests|FullyQualifiedName~AgentPageContextStateTests"
```

## Performance benchmarks

Run the full suite in Release to measure execution time and managed allocations:

```powershell
dotnet run --project tests\Lavari.Benchmarks\Lavari.Benchmarks.csproj -c Release -- --filter '*' --exporters markdown csv
```

For comparison with the .NET 11 performance sweep, use BenchmarkDotNet
`0.16.0-preview.2` as a temporary local override in `Directory.Packages.props`:
the pinned stable `0.15.8` does not recognize .NET 11. Restore the stable pin
afterward. Compare results with the same runner, runtime, and input data.
The 25-job search requests page 2 and measures an empty page; the 100-job
search measures a populated page.

The permission-aware image-list benchmark uses synthetic linked records in
in-memory SQLite. A short in-process .NET 11 run on a Ryzen 9 8945H measured
about 100 ms before and 13 ms after adding image-reference indexes at 1,000
images; the indexed run allocated about 562 KB per request. These are local
measurements, not a VPS capacity estimate.

The assistant read benchmark measures real permission-aware chat-item
hydration with 100 and 1,000 sibling items. It does not call Gemini or change
the computer's power plan. Run it in-process with the pinned stable runner:

```powershell
dotnet run --project tests\Lavari.Benchmarks\Lavari.Benchmarks.csproj -c Release -- --filter '*AgentReadBenchmarks*' --inProcess --warmupCount 1 --iterationCount 3
```

A short local .NET 11 run measured about 0.43 ms and 117 KB allocated per
hydration at 1,000 items after removing whole-job materialization. This is a
small synthetic sample, not a latency guarantee or whole-host VPS estimate.

## Design documents

Appearance settings are available under **Account settings**. System follows
the device's light/dark preference; highlight colors use curated palettes.
Administrators must explicitly grant existing roles Account Appearance Read
or Alter access. Full Access includes the registered module.

- [Application design](APPLICATION_DESIGN.md)
- [Technical specification](TECHNICAL_SPEC.md)
- [Agent rules](AGENTS.md)

## Repository contents

- `src/` — Aspire AppHost, ServiceDefaults, Blazor Web host, API class library,
  Material 3 Razor component library, Contracts, Application, Domain and
  Infrastructure.
- `tests/` — Unit tests, Integration tests and BenchmarkDotNet benchmarks.
- `.gitignore` excludes generated .NET build output, IDE files, and other local
  artifacts.
