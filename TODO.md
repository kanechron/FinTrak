# FinTrak — TODO

## Bugs / Stability
- [x] **Bill detection coverage** — revisit detection logic; some recurring bills not surfacing for users with less transaction history or irregular amounts
- [ ] **Retire the per-PlaidItem SemaphoreSlim sync lock** — added to fix a race condition where overlapping sync triggers (manual click + webhook, or two rapid manual clicks) for the same PlaidItem could both read the same stale cursor and double-insert transactions. This lock only coordinates within a single process/container. It silently stops working the moment sync is triggered from outside the main backend process — e.g. a scheduled auto-sync moved to its own worker/container, a queue consumer, or horizontal scaling to multiple backend replicas. If any of that happens, replace it with a DB-level mechanism (Postgres advisory lock, or an atomic claim via conditional UPDATE on PlaidItems) that's visible across processes.
- [ ] **Revisit `NormalizeNameUtil`** — expect to keep extending/reworking this as new merchant name formats show up (bank descriptor quirks, new institutions, etc.); no backfill needed for the current data (a DB reset after the last fix re-synced everything through the corrected logic), but check `NormalizeNameUtil.cs` itself when this comes up again rather than assuming it's finished.
- [ ] **Expand ErrorHandlingMiddleware with typed exceptions** — `ApiBaseController`'s `NotFoundError`/`ValidationError`/`ForbiddenError` helpers only work from inside a controller action. Code in `FinTrak.Infrastructure` (repositories/services) has no access to those helpers or to `IActionResult` at all, so a failure deep in business logic can currently only throw a plain `Exception`, which the middleware flattens into a generic 500 even when it's really a 404/400/403. Fix: define custom exception types (e.g. `NotFoundException`) that carry their intended status code, and have the middleware's catch block map recognized exception types to the right status/`ErrorResponseDto` instead of always returning 500.
- [ ] **PDF import creates categories** — `PdfImportService` creates a new system category for any category name Claude Haiku pulls from an uploaded statement that doesn't already exist. That lets uploaded PDFs indirectly add categories, and categories are global, so every user sees them. Categories should have one source of truth: PDF-imported transactions with an unknown category should be left Uncategorized instead of creating a new one.
- [ ] **Dead UserId in the DB** — the `Bills` table has rows whose UserId no longer belongs to a live user. Clean them up, and prevent new ones from appearing.
- [ ] **Bills pile up and never get deleted** — one user (James) has 880 bills in the DB. Not all of them appear on the frontend, but none are being deleted. Find out why they accumulate and clean up the ones that shouldn't exist.

## Design Improvements
Not bugs, nothing here is broken today. These restructure existing code so it's easier to extend.
- [x] **HIGH PRIORITY: Replace AutoMapper with our own mapping service** — done 2026-12-30: the `AutoMapper` package is removed, and the Profile classes are replaced with hand-written mappers in `FinTrak.Api/Mappings/` (`TransactionMapper`, `BillMapper`, `AccountMapper`, `GoalMapper`, `CategoryMapper`).
- [ ] **Sync only the webhook's PlaidItem if users ever link more than one bank** — the Plaid webhook identifies a single item, but `IPlaidSyncService.Sync` loops over all of the user's PlaidItems. That's harmless today because no code path gives a user a second PlaidItem (nothing in the DB prevents it, though). If multi-bank linking is added, add a way to sync one item so a webhook for one bank doesn't re-sync the others.
- [ ] **Per-item view when multi-bank linking is added** — the user picks which PlaidItem (bank) they're viewing, and reports, budgets, balances and transactions are scoped to that one item. Don't merge items together at first. A combined "all banks" view can come later once per-item works. Sync and account resolution already run per item.
- [ ] **Route all Plaid syncs through a dedicated sync channel** — today each sync trigger calls the sync logic directly. Instead, every trigger (manual Sync button, scheduled auto-sync from Settings, Plaid webhooks, sync-after-linking) writes a "sync this PlaidItem" message to a `Channel`, and one `SyncBackgroundService` reads it and runs the sync, using the same pattern as the rules pipeline (scope per job, type-switch if more job types appear). Gains: one entry point and one place for sync logic; a single reader means two syncs of the same item never overlap; duplicate requests for an already-queued item can be skipped. Decide before building: (1) the manual Sync button currently waits for completion to show syncing/done/error, but with a channel the request returns immediately, so the UI needs job status (the existing `SyncQueue` entity could hold it for polling) or the request waits on its own job; (2) a single reader serializes every user's syncs, which is fine at current scale, and adding parallel readers later means keeping a per-item guard (the existing semaphore); (3) in-memory queued jobs are lost on restart, which is acceptable for auto-sync, or persist jobs in `SyncQueue`. Keep the SemaphoreSlim inside the sync method regardless. This does not replace the cross-process DB-level guard in the item above, since a channel is still single-process.

## Settings
Finish these before the mobile port; several also cover App Store requirements (see App Store Readiness).
- [ ] **Per-user settings architecture** — the foundation for everything below. Same idea as the Rules field map (JSON stored and loaded per-key), but per-user and DB-backed instead of a static file, so it must be `AddScoped` (not `AddSingleton` like the field map), loaded via the authenticated user's id, not shared across users. Includes making each Settings tab actually save.
- [ ] **Notifications** — split *what* the user wants from *where* it's delivered. Preferences are per user and identical on every platform (bill reminders, SAD "running hot" alerts, sync failures, weekly report). Delivery channels are per device/address: a Web Push subscription per browser (desktop browsers and installed iOS web apps support it via a service worker), a mobile push token per phone, email. The backend checks preferences once and sends to every registered channel. Push must be optional and must not include sensitive details (e.g. "A bill is due tomorrow", not the amount or payee).
- [ ] **System broadcast notifications (parked)** — a notification sent to every user that isn't tied to any one user's data (e.g. "Scheduled maintenance tonight"). Deliberately out of scope for the first notifications pass; leave room for it as a notification source, but don't build it yet.
- [ ] **Plaid webhook notifications (parked)** — `ITEM_LOGIN_REQUIRED` (reconnect your bank), `PENDING_EXPIRATION` (connection expiring soon), `NEW_ACCOUNTS_AVAILABLE` (new account found). Needs a public webhook endpoint, Plaid signature verification, and PlaidItem → user mapping; once received, each is treated as an ordinary app event in the notifications pipeline. Out of scope for the first notifications pass.
- [ ] **Notification bell and history (parked)** — ship these together. The bell is the in-app notification center. History is a table of the user's notifications that auto-deletes entries after a set time (14 days for now), and a "see all" option shows them, including anything new since the user last opened it. Possible future addition; the first pass covers email and push. Toast notifications are parked as well, since they need a way to reach an already-open browser.
- [ ] **Auto-sync frequency** — user-configurable scheduled sync; becomes another trigger for the sync channel above.
- [ ] **Automatic reports** — scheduled background job (same pattern as the rules pipeline); decide delivery (in-app, email, push).
- [ ] **Configurable inactivity timeout** — currently hardcoded to 30 minutes in `App.tsx`.
- [ ] **Transaction page size** — configurable limit for how many transactions load at once.
- [ ] **In-app account deletion** — reachable from Settings; deletes the user's data and revokes their Plaid items (`DeleteUserAccountService` exists, so verify it's wired up end to end).
- [ ] **Privacy policy link** — accessible from inside the app, not just the website.
- [ ] **AI consent for PDF import** — explicit confirmation before a statement is sent to Anthropic's Claude for extraction.

## App Store Readiness
Requirements from Apple's App Review Guidelines. Whether FinTrak gets a public listing is still undecided; TestFlight/personal distribution is the fallback.
- [ ] **Decide on public listing** — 5.1.1(xi) says apps in banking/financial services "should be submitted by a legal entity... and not by an individual developer". Options: submit as an individual and respond if flagged, form an LLC (check state fees/requirements first), or skip the public listing and distribute via TestFlight.
- [ ] **Sign in with Apple** — required by 4.8 because Google Sign-In is offered.
- [ ] **Privacy policy page** — hosted page linked in App Store Connect and in the app (5.1.1(i)); must name what's collected, every third party it's shared with (Plaid, Anthropic), and how retention/deletion works. Also fill out the App Store privacy label.
- [ ] **Reviewer demo account** — 2.1(a) requires working login credentials; reviewers can't link a real bank through production Plaid, so seed a demo user with realistic data.
- [ ] **Specific review notes** — 2.3(a) rejects generic descriptions; spell out Plaid linking, AI PDF import, and the rules engine.
- [ ] **Check third-party terms** — confirm Plaid's and Anthropic's terms allow FinTrak's use of them (5.2.2).
- [ ] **In-app disclaimer** — already in the README; still needed in the app itself (footer or onboarding): FinTrak is a personal project, not a financial advisory tool, and data shown is for informational purposes only.

## Mobile App
- [ ] **Token-based auth for mobile** — the web app uses HTTP-only cookies, which don't carry over to a native app. Sign in through the system browser (PKCE), store tokens in secure storage, and have the API accept a bearer token alongside the cookie.
- [ ] **API compatibility policy** — older app versions will keep calling the API after updates ship, so decide on versioning or a backward-compatibility rule before the first release.
- [ ] **Production readiness** — confirm automated DB backups on the droplet, review at-rest protection for stored third-party credentials, remove the leftover debug logging in `Program.cs`, and deploy pending migrations (`GoalPriorityEnforcement`, `RulePriorityEnforcement`).
- [ ] **React Native app (iOS/Android)** — likely Expo. One codebase for both platforms; reuse the API layer and types. Charts must be rebuilt (Recharts doesn't run in React Native; evaluate Victory Native XL or react-native-gifted-charts) so prototype the LTE chart first, as it's the hardest. Plaid has an official React Native Link SDK. Hover tooltips become press interactions, and the Reports side panel becomes navigation or a bottom sheet.

## Rules
- [ ] **`IN` operator** — commented out in the `Operator` enum and `rules.ts`, removed from `rulefieldmap.json` until list-membership matching exists.
- [ ] **Manual-entry trigger** — waits on the add/edit `TransactionFormModal`, currently commented out in `Transactions.tsx`.
- [ ] **`BillFlag` action** — allowed by the field map but not handled in `SetAction` yet ("mark as a bill").

## Transactions
- [ ] **Re-enable add/edit transaction modal** — `TransactionFormModal` is commented out in `Transactions.tsx` ("edit temporarily disabled").
- [ ] **De-normalize merchant names** — normalized names are stored all-lowercase; convert to Title Case for display.

## Bills
- [ ] **Add Bill modal category list** — shows all categories in one flat dropdown; split into parent/subcategory lists like the Transactions modal.
- [ ] **Bill period snapshots** — create a snapshot of every elapsed bill period, and add a section for viewing how each past bill period went.

## Reports
- [ ] **Reports page renovation (frontend and backend)** — the page needs a serious overhaul on both sides. Start with the data sources: Budget Performance and Category Spending disagree for the same category. Example: the Food budget is $150/month and Budget Performance shows $47 spent, but Category Spending shows almost double that for the same category. Check the code behind both and make sure they pull from the same source (likely differences to check: date window, parent vs. detailed category matching, and exclusion filters).
- [ ] **"What do I do now" reports** — prescriptive reports where the output is an action, not a chart. Organized by three user states: get back in the green (overspent), stay in the green (on track, or a goal was reached), and get greener (surplus money). Decide early how prescriptive the wording should be, since telling users where to put money edges toward financial advice (frame as education, add a disclaimer). Ideas:
  - [ ] **Budget pacing** (back in the green) — "You have $103 left for Food with 9 days to go, about $11/day."
  - [ ] **SAD fix-it suggestions** (back in the green) — when a category runs hot, name the merchants driving it and what cutting back would save.
  - [ ] **Goal pathing** (stay in the green) — "To hit your $2,000 goal by June, set aside $X per paycheck."
  - [ ] **Budget suggestions** (stay in the green) — offer a budget for a category based on its trailing average, maybe with a target reduction.
  - [ ] **Subscription review** (lower priority, come back to it) — recurring charges the user hasn't touched in a while, with a "cancel?" nudge.
  - [ ] **Surplus guidance** (get greener) — needs the most design work. Open question: how FinTrak detects a surplus (income minus spending, unspent budget, or balance above a cushion).
- [ ] **Projected monthly outcome** — estimated income (detected from pay period frequency) minus confirmed bills; designed to give a directional picture of future financial health, not exact figures.
- [ ] **Category drift over time** — track month-over-month percentage share per category, not just raw totals, to surface shifts like "dining went from 12% to 22% of spend over 6 months" that flat totals hide.
- [ ] **Recurring-but-unflagged spend detection** — reuse `IBillDetectionService`'s trigram/frequency pattern logic against non-bill categories to surface recurring spend users haven't consciously tracked as a bill (subscriptions, weekly habits).
- [ ] **Income volatility / pay stability score** — for irregular income, a coefficient-of-variation-style metric on detected pay-period deposits; feeds a confidence band into the projected monthly outcome feature instead of a single point estimate.
- [ ] **Category correlation** — Pearson correlation across monthly category totals to surface categories that move together (e.g. dining spikes tracking with entertainment spikes); reuses the same monthly aggregation pipeline as the trend regression work.

## AI
- [ ] **AI budgeting assistant** — user inputs a goal (or pulls from existing Budget/Goal items) and Claude returns a personalized plan to reach it; consider what data to pass as context (spending history, bills, income estimate). Needs the same explicit third-party AI consent as PDF import.

## UX
- [ ] **Cross-page consistency pass** — square away visual and behavioral inconsistencies between pages; settle the design language before the mobile build.
- [ ] **Report timeframe indicators** — the Reports page doesn't make clear which time window each report covers. Add a visible indicator to each report (e.g. "Selected range: Jan 1 to Mar 31" on charts that follow the date range picker, "Trailing 12 months" on LTE, "This month so far" on SAD), since some follow the picker and some use fixed server-side windows.
- [ ] **Spending alerts date range** — the SAD widget on the Dashboard ("spending alerts") needs to make its date range clearer: this month so far, compared against the trailing average.
- [ ] **Filter and search bar redesign** — on every page that has them, the filters and search bars are small, feel unorganized, and leave a lot of white space. Rework them so the pages feel more cohesive.
- [ ] **Apply-on-submit filters** — Transactions/Reports filters currently re-fetch on every keystroke/toggle; require a button push to apply so filter changes don't hammer the server.
- [ ] **Error pages** — dedicated 404, 500, and auth-error pages/components.
- [ ] **UI redesign** — navigation overhaul and visual refresh; evaluate light mode or theme toggle.
- [ ] **Loading skeletons** — replace blank states during fetch with skeleton loaders.
- [ ] **Onboarding flow** — first-time users land on an empty dashboard with no guidance; short setup wizard (link bank, first sync, add a budget) to reduce drop-off.

## Docs
- [ ] **README: How to use** — walkthrough of core flows (sync, budgets, bills, goals, reports, rules) aimed at a new user.

## Testing
- [ ] **Exclusion receipt logic** — one receipt per apply, no duplicate on re-run, correct re-summarizing when two rules overlap, reversal on delete.
- [ ] **Rule `Kind` validation** — mixed kinds rejected, duplicate exclusion flag, invalid flag name, `Undefined` kind.

## Platform
- [ ] **Full data export** — let users export all their data as JSON for portability and backup.
