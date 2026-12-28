# Highland Bluff member service

ASP.NET Core 10 and PostgreSQL. One seeded Highland Bluff Health Partners ACO tenant, six synthetic JSON files, no live vendor calls or worklist UI. **Never call the synthetic numbers.** A worklist is a review queue, not permission to contact.

| Fixture state | Golden | Revoked | Deceased | Listed | Phone-permitted |
|---|---:|---:|---:|---:|---:|
| [Original v1](tests/FixtureScenarios.cs) | 112 | 15 | 0 | 95 | 63 |
| [After Corvana v2](tests/CutoverTests.cs) | 113 | 16 | 1 | 94 | 61 |

## Corvana change note

Mapped nested v2 profiles and consent. Atomic upserts by normalized Corvana ID updated four records, added one; replay changed nothing. Newest field wins (v1 snapshot versus source_updated_at); ties favor safety, then stable hashes. Explicit closures count. Qualifying claims beat same-day openings by service date; later openings can reopen gaps.

Deferred deletion because v2 is partial. Opt-outs and deaths always block outreach. Quarantine invalid consent; exclude PHI from logs and URLs.

On unsafe outreach, failed lookups or empty 6am Pacific worklists, pause imports. Preserve lists, restrictions and outcomes. Alert Colleen and on-call; include Mateo for consent. Unknown scope pauses all outreach. Without replay, Colleen and Mateo jointly approve release after reconciling page counts and consent differences.

## Reviewer quick start

[Railway service](https://highland-api-production.up.railway.app) | [Liveness](https://highland-api-production.up.railway.app/health) | [Readiness](https://highland-api-production.up.railway.app/ready)

**No operator key is needed on the hosted review sandbox.** `POST /demo/session` without credentials or a body creates a **new empty, isolated tenant** for 15 minutes. Keep its bearer in memory and use it throughout; a second session cannot resume the first. Only the exact checksum-pinned fixture bundles can be imported. Use HTTPS outside localhost. Don't log headers, request bodies or member responses.

### Swagger UI

[Hosted Swagger UI](https://highland-api-production.up.railway.app/swagger/index.html) | [Hosted OpenAPI JSON](https://highland-api-production.up.railway.app/swagger/v1/swagger.json) | [Local Swagger UI](http://127.0.0.1:8080/swagger/index.html) | [Local OpenAPI JSON](http://127.0.0.1:8080/swagger/v1/swagger.json)

1. Open Swagger UI. Expand **POST /demo/session**, click **Try it out**, then **Execute** without a body or credentials. Copy only the returned `access_token`. Click **Authorize**, paste it **without** the `Bearer` prefix, authorize and close. Use this one session throughout. Never enter an operator credential in Swagger.
2. Execute **POST /ingest** twice with `{}`. Check `GET /admin/status` for 113 golden records and `duplicates=128`, `changed=0` on replay. Execute **POST /worklist** with `{}`. For one team, copy a returned `care_manager` into the JSON body as `care_manager`.
3. Choose a synthetic row with `phone_block: null`. Use its `member_id` in `/members/lookup` and as `term` in `/members/search`. Send its `member_id` and `version_id` to `/precontact`, in the JSON body only. Continue only if `allowed: true`. **Do not place a call.**
4. Simulate **POST /outcomes** with that ID, `no_answer`, the generated UUID and UTC time. Execute the same body twice. Expect 201 then 200 with the same `entry_id`. Read `/outcomes/history` using that member ID and check `/admin/status` for one outcome.

The UI and spec are served locally by Swashbuckle, without a CDN or external validator. Authorization is not persisted. A page reload forgets the token. An expired token returns 401; start a new sandbox and re-ingest. The Swagger page is API documentation, not a worklist UI.

### PowerShell alternative

This walkthrough prints only health and aggregate results:

```powershell
$base = 'https://highland-api-production.up.railway.app'  # or http://127.0.0.1:8080
Invoke-RestMethod "$base/health"
Invoke-RestMethod "$base/ready"
$auth = Invoke-RestMethod -Method Post -Uri "$base/demo/session"
$headers = @{Authorization="Bearer $($auth.access_token)"}
function Send-Json($route, $body) {
    Invoke-RestMethod -Method Post -Uri "$base$route" -Headers $headers -ContentType 'application/json' -Body ($body | ConvertTo-Json -Depth 6)
}
$run = Send-Json '/ingest' @{}
$replay = Send-Json '/ingest' @{}
$replay | Select-Object duplicates, changed
$page = Send-Json '/worklist' @{limit=50}
$first = $page.items | Where-Object { $null -eq $_.phone_block } | Select-Object -First 1
if (!$first) { throw 'No unblocked example on this page.' }
$member = Send-Json '/members/lookup' @{member_id=$first.member_id}
$search = Send-Json '/members/search' @{term=$first.member_id}
$team = Send-Json '/worklist' @{care_manager=$first.care_manager; limit=10}
$check = Send-Json '/precontact' @{member_id=$first.member_id; version_id=$first.version_id}
if ($check.allowed -ne $true) { throw 'Precontact denied. Stop the simulation.' }
$event = @{member_id=$first.member_id; version_id=$first.version_id; idempotency_key=[guid]::NewGuid()
           occurred_at=[DateTimeOffset]::UtcNow.ToString('o'); outcome='no_answer'}
$receipt = Send-Json '/outcomes' $event
$retry = Send-Json '/outcomes' $event
$history = Send-Json '/outcomes/history' @{member_id=$first.member_id}
$status = Invoke-RestMethod -Uri "$base/admin/status" -Headers $headers
$status.counts
```

Expected: replay `duplicates=128`, `changed=0`; status `golden=113`, `listed=94`, `outcomes=1`. The example records a synthetic event, not a real call. No sandbox can authorize safety release or access the operator tenant.

### Verify the migration

In a **new demo session**, send the following JSON bodies to `POST /ingest` in sequence. Demo sessions replay archived files independently of operator retirement. Nothing is deleted when one version is omitted.

| Body | Expected result |
|---|---|
| `{"version":"v1"}` | 115 v1 rows, eight claims, 112 golden. |
| `{"version":"v2"}` | Five v2 rows, eight duplicate claims; four existing IDs updated, one added. 108 original versions unchanged. |
| `{}` | Both versions and shared claims: 128 duplicates, zero changes. |

`GET /admin/status` shows `v1_rows`, `v2_rows`, `new_v1_facts` and `new_v2_facts` per run. `GET /metrics` exposes `highland_member_facts_by_version{version="v1"}` and `version="v2"` (115 and 5). These are unique stored facts by first accepted version, not people or attempts. The 116 distinct IDs collapse to 113 people. The 94 listed have 135 open gap instances: 41 score two, 53 score one.

### Operator cutover and recovery

The [vendor cutoff](fixtures/corvana_v2_changelog.md) is **2026-12-28 00:00 UTC** (Dec 27, 16:00 Pacific). The switch is explicit, not a machine-clock job. `GET /` reports `v1_enabled`, `default_export` and `operator_ingest_paused`.

1. Keep the existing PostgreSQL database. For a clean local historical bootstrap use `HIGHLAND_V1_ENABLED=true` (default), then `POST /ingest {}`. This loads both member versions in one transaction. The five-row v2 file is a partial page, not a replacement population.
2. On a populated tenant after cutoff set `HIGHLAND_V1_ENABLED=false`, restart, and ingest `{}`. No v1 member pages are read. Explicit v1, both or page-only requests return 409. Shared metadata and claims are still fetched. A missing v1 dictionary is reported as partial, not a blocker for independently validated v2 rows. A clean v2-only repeat has 13 duplicates. Do not bootstrap an empty operator database from the five-row sample alone.
3. Before **06:00 America/Los_Angeles** check readiness, latest successful run time and row counts, representative lookups, worklist partitions and fresh precontact decisions. The [cutover test](tests/CutoverTests.cs) holds a write mid-transaction and reads the last committed list. [Failure tests](tests/CutoverFailureTests.cs) cover quarantine and recovery. An unreadable v2 page keeps that list visible for review but blocks automatic phone permission until verified recovery.
4. On the triggers in the change note, stop the refresh producer and set `HIGHLAND_INGEST_PAUSED=true` with v1 still off. New operator imports return 409. Reads and outcome writes continue. Don't truncate, restore an older database or roll back to a v1-only binary. Investigate, correct the source, clear the pause and replay v2; confirm counts, safety and outcomes before resuming outreach. Scheduling, alerting and incident response are manual.

**Safety gates:** startup rechecks tenants with legacy approvals before readiness. A misrouted export is rejected but independently recognizable stops survive. Both versions require explicit consent. During an import or after a projection rollback, committed lists remain readable but phone approval is blocked. Only a successful retry of the same canonical batch clears a failed projection receipt. With no vendor export ID, a failed v2 page requires prior evidence for that page and renewed coverage of its known keys at equal or newer times. An unrelated shorter page is insufficient. Where recovery cannot be proven, keep the gate closed for manual investigation.

A row without a trustworthy member ID cannot be released by substituting another row at the same page position. It requires manual reconciliation. Recognizable opt-outs and deaths remain binding even when a member export arrives through the claims or metadata resource.

**Release procedure (Colleen):** when consent scope is uncertain, pause outreach tenant-wide rather than guess. Request Corvana replay of the affected page and verify its source timing. Reconcile expected and received rows, unique IDs, duplicates, rejects and golden counts. Compare per-member consent and death changes in restricted storage only. Require zero unresolved discrepancies, no forbidden precontact approvals and unchanged versions on repeat replay. Keep PHI out of logs, URLs and public artifacts.

The service enforces phone gates and hard stops; operators pause other channels and collect the evidence. If replay is impossible, require recorded joint approval from **Colleen and Mateo** for controlled manual reconciliation before releasing the hold. There is no bypass API or automated sign-off. Approval never lifts a hard stop.

**Operator controls:** `HIGHLAND_REVIEW_SANDBOX=true` enables keyless sessions on a synthetic-only deployment. Default off (404); disabling also rejects existing demo tokens. Six starts per rolling minute, at most 20 sandboxes including those awaiting cleanup; 429 includes `Retry-After`. Expiry is enforced on every request. A once-per-minute worker removes only expired, explicitly marked demo tenants and their records, even after disabling. The operator credential is separate: exchange `HIGHLAND_API_KEY` privately at `POST /auth/token` with `Authorization: Bearer <operator key>`. Random tokens are stored as digests, expire after 900 seconds, and bind the actor and tenant server-side. Neither a tenant field nor manager selection grants access.

## Run locally

Use Git, PowerShell and Docker with Compose. Tests also need the .NET 10 SDK. On first start, generate independent process-local secrets without printing them:

```powershell
git clone https://github.com/choubeyamal23/highland-bluff-ingestion.git
Set-Location .\highland-bluff-ingestion
function New-LocalSecret {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes); [Convert]::ToBase64String($bytes) } finally { $rng.Dispose() }
}
$env:PGPASSWORD = New-LocalSecret
$env:HIGHLAND_API_KEY = New-LocalSecret
$env:HIGHLAND_REVIEW_SANDBOX = 'true'   # optional; only for the synthetic walkthrough
docker compose up --build -d
if ($LASTEXITCODE -ne 0) { throw 'Compose startup failed.' }
$ready = $false
for ($i = 0; $i -lt 30 -and !$ready; $i++) {
    Start-Sleep -Seconds 1
    try {
        $ready = (Invoke-RestMethod 'http://127.0.0.1:8080/ready' -TimeoutSec 2 -ErrorAction Stop).status -eq 'ready'
    } catch { $ready = $false }
}
if (!$ready) { throw 'API not ready after 30 attempts. Check docker compose ps.' }
```

Use the quick start with `$base = 'http://127.0.0.1:8080'`. For the persistent seeded tenant instead, replace the `$auth` line with `$auth = Invoke-RestMethod -Method Post -Uri "$base/auth/token" -Headers @{Authorization="Bearer $env:HIGHLAND_API_KEY"}`. `docker compose down` retains the database volume: keep the same database password on restart. If you set `HIGHLAND_LOCAL_PORT`, update the readiness URL and base too.

Without Compose, provide `PGHOST`, `PGPORT`, `PGDATABASE`, `PGUSER`, `PGPASSWORD`, `HIGHLAND_API_KEY` (32-512 visible ASCII characters) and optionally `PORT` (default 8080); run `dotnet run --project .\src\Highland.Api.csproj` or deploy the root Dockerfile. Startup applies numbered SQL migrations under a PostgreSQL lock. Railway supplies `PORT`; its PostgreSQL service supplies the five `PG*` variables.

The connection pool is capped at 16 per app instance. An empty database binds to one projection policy (year, qualifying codes, name families). A conflicting configuration or a populated legacy database without a known policy fails readiness and refuses reads and writes, so rolling back a year cannot reactivate a stale projection. Use a separate database and a controlled rebuild including historical safety evidence, outcomes and decisions before changing policies or migrating an unbound store. There is no automatic year rollover. Cooldown is evaluated at read time.

**Upgrade constraint:** drain old writers before applying migrations and run only one compatible writer version. Never roll back to a pre-010 or otherwise incompatible writer after retaining channel restrictions: it cannot interpret those facts safely. The version fallback covers missing or stale **read cards**, not mixed-version evidence processing. Roll forward or rebuild and revalidate from all evidence before resuming writes.

`dotnet test .\Highland.slnx -c Release` runs domain and HTTP integration tests against disposable PostgreSQL 17, not Railway. No vendor or hosted credentials are needed. The full Release suite passed **112/112** at [2a6f337](https://github.com/choubeyamal23/highland-bluff-ingestion/commit/2a6f33735262a67b3fe2619a7540a303c0959f74). After the final safety fixes at [1c539c8](https://github.com/choubeyamal23/highland-bluff-ingestion/commit/1c539c853a509662a3093688c9cb3b0b6cece97c), **5/5 focused checks** passed: unidentified rows, both misrouted resources, verified page recovery and demo replay. The full suite was not rerun at that revision.

**Identity invariant:** every adapter must pass source IDs, including claim keys, through `Canonical.Id` before hashing or matching. [The v1 overlap test](tests/IngestionTests.cs) imports raw paged JSON without demographic match keys: 50 golden records stay 50 after a padded/mixed-case update and claim, then become 52 for two genuine additions. Exact page and full replays preserve versions. New formats should map to the same canonical facts; this implementation assumes no unreleased schema.

### Upstream HTTP policy (mocked vendor)

Railway and normal local startup still read files. No live source or vendor credential was supplied. The [HTTP transport](src/Feeds/HttpExportTransport.cs) is injectable **in application code only**, via `ApiHost.Build(args, operatorSource)` with a trusted, operator-owned HTTPS `HttpClient`. There is no HTTP endpoint, URL parameter or environment switch for choosing a source. Demo sessions always read the checksum-pinned bundled files. The [same traversal](src/Feeds/FixtureFeed.cs) validates the dictionary and pages, constructs only the documented resources and never follows a supplied URL.

All HTTP readers share a process-wide budget: one request in flight, at least 200 ms between attempts, including metadata, pages, claims and retries. A 429 pauses the shared queue. `Retry-After` accepts seconds or an HTTP date. Delays over 30 seconds defer the import rather than retry early. Without a header, retries wait 250/500/1,000 ms plus 0-150 ms jitter. Each GET has a 15-second attempt deadline and 4 MiB response cap. Retry 408/429, 500/502/503/504 and transient connection failures up to three times; stop on permanent errors or caller cancellation. Terminal source failures reach the same failed-run and quarantine path without storing error bodies.

Run `dotnet test .\Highland.slnx -c Release --filter "FullyQualifiedName~Upstream"` with Docker. The [mock handler tests](tests/UpstreamTests.cs) serve the five exports in memory through the real import endpoint and PostgreSQL. They exercise a throttled middle page, both header formats, concurrent pacing, cancellation, bounded failure, recovery and unchanged replay. This is not a live vendor integration or a distributed limit.

## API contract

`GET /`, `/health`, `/ready`, Swagger assets and the OpenAPI spec, the optional sandbox entry point and the operator key exchange are public routes. Everything else requires a session bearer. JSON uses snake case. **No query strings or identifiers in paths.** Use a JSON object for data POSTs. Invalid bodies return 400, bad/expired sessions 401, unauthorized safety decisions 403, absent or out-of-scope resources 404, conflicts 409. Responses are non-cacheable.

| Route | Request and behavior |
|---|---|
| `GET /session` | Current tenant and actor. |
| `POST /ingest` | `{}` loads the configured exports and shared claims. Optional `version` is `v1`, `v2` or `both`. `{"page":2}` replays a v1 member page after a complete v1 or combined run. Busy, paused or retired requests return 409. Partial or failed input returns 422 with safe codes. |
| `GET /admin/status` | Last 20 runs, run count, source vs golden counts, queue counts, active quarantine, most recent historical error. `changed` counts projected updates and retired records, not input rows. |
| `GET /admin/audit` | Latest 100 committed actions with role, tenant, timestamp, result and opaque reference. No raw member data. |
| `GET /admin/quarantine` | Oldest 100 active dead letters with code, scope, timestamps and reference. Payloads stay in PostgreSQL; correct the bundled files and replay a full ingest. |
| `GET /metrics` | Tenant-scoped Prometheus text: database counts, latest full snapshot age vs last ingest transaction time, successful HTTP latency buckets and separate failures. Timings reset on restart. No vendor throttling is simulated. |
| `POST /admin/provenance` | `member_id`: aliases, field and gap evidence hashes, source page/row references, outcome references and link decisions. Bounded to 200 facts, 200 outcomes and 50 decisions. |
| `POST /members/lookup` | `member_id` accepts any current alias. Returns the golden ID, aliases, version, gap state, assignment and contact flags. |
| `POST /members/search` | `term`: ID or name prefix (including current alias names), or exact current normalized phone. One result per golden record. Optional `limit`, `after`. |
| `GET /managers` | Current routing groups and listed counts. Case variants share one partition, matching the worklist filter. A null manager is unassigned. |
| `POST /worklist` | `{}` for all, or `care_manager`, `language`, `unassigned`, `limit`, `after`. Filter before paging. Sort by distinct reconciled open gap count descending, then golden ID ascending in byte order. |
| `POST /precontact` | `member_id`, optional `version_id`. Re-reads committed state; only `allowed:true` returns a phone. A stale version, hold, missing permission, unusable phone or failed request is not approval. |
| `POST /outcomes` | `member_id`, `idempotency_key` (UUID), `occurred_at` (ISO instant with offset), `outcome`, optional observed `version_id`. New 201, same retry 200, conflicting key reuse 409. |
| `POST /outcomes/history` | `member_id`, optional `limit`, `after`. Durable entries for current aliases, newest event first. |
| `POST /admin/coverage` | `member_id`, `care_manager`, `starts_at`, `ends_at` with offsets. Half-open interval, overlaps rejected across aliases. Expiry restores base assignment. |
| `POST /admin/coverage/history` | `member_id`, last 50 assignments. |
| `POST /admin/reviews` | `{}` or `safety`, `limit`, `offset`; response `next_offset`. Shows affected aliases, candidate IDs, version, ownership, due time and escalation. |
| `POST /admin/identity` | `member_id`, `other_id`, their current `version_id` and `other_version_id`, `decision` (`link` or `separate`). For a linked pair send the same version twice. Only supported candidates can link. |
| `POST /admin/reviews/acknowledge` | `member_id`, `version_id`, `reason` from a routine review. Acknowledges the current version without changing contact restrictions. |
| `POST /admin/confirm-safety` | Same fields, reason `safety_confirmation`. Requires a distinct consent-lead session and current, explicit safe facts. Cannot authorize unknown, revoked or deceased records. |

For search, worklist and outcome history, `limit` defaults to 50 (1-50). Send `next` unchanged as `after` in the next body with the same filters. A null `next` ends the sequence. Pages are stable for a fixed dataset, not a frozen snapshot across requests. Outcome history, coverage history and provenance each read aliases and their evidence in one repeatable-read snapshot so a concurrent split cannot mix identities.

Outcome vocabulary: `no_answer`, `voicemail`, `reached`, `wrong_number`, `opt_out`, `reported_deceased`. Record historical reports even after eligibility changes. Only the latest event changes last contact. `wrong_number` suppresses that channel, not the list entry; supply `version_id` to attribute a delayed report to the previously seen number. An opt-out or reported death is a safety signal.

The operator key represents practice staff. They resolve identity ambiguity and acknowledge routine flags. A split keeps claims and outcomes on their original aliases and holds both sides. An optional, independently provisioned **different** `HIGHLAND_MATEO_KEY` uses the same token exchange for the consent lead. Confirmation applies only to current separation or re-enrollment evidence. It cannot override an opt-out or death from either version.

Practice staff have four business hours for safety and one business day for routine cases. For this California ACO, assume 09:00-17:00 Monday-Friday in `America/Los_Angeles`, observing daylight saving but not holidays. Instants are stored and returned in UTC; business hours do not affect event ordering. The earliest opening time follows an ongoing issue across identity changes. Overdue cases are marked for practice leads; consent questions go to Mateo. Escalations are visible, not notifications.

## Kickoff decisions and executable evidence

Source: Colleen's kickoff discussion. The export dictionary describes fields, not the outreach policy.

| Decision | Implementation and reproducible evidence |
|---|---|
| Hard rule: revoked, deceased, held or zero-gap records never enter an agent list. Recheck before outreach. | [Eligibility](src/Domain/MemberState.cs) and [Lookup_and_precontact_use_fresh_scoped_state_even_for_an_older_list](tests/WorklistTests.cs). |
| Colleen: unknown means not yet asked, **not revoked**. Pending enrollment alone is not exclusion. A wrong or unusable number blocks phone only; keep otherwise eligible people listed for an authorized alternative or manual review. | [Merge](src/Domain/MemberMerge.cs) and [Pending_is_not_excluded_and_review_is_not_phone_permission](tests/MergeTests.cs). |
| Identity: normalize every source key first; never join solely on household phone. | [Canonical keys](src/Domain/Facts.cs), [matching](src/Domain/Identity.cs) and [V1_canonical_overlap_updates_one_golden_and_only_two_new_keys_grow_the_count](tests/IngestionTests.cs) (50 to 50 to 52). |
| Reconcile per measure and service year before ranking; use latest explicit language and effective assignment. | [Gap rules](src/Domain/GapReconciliation.cs), [Claim_uses_service_year_and_only_qualified_evidence_can_close_a_distinct_gap](tests/MergeTests.cs) and [Effective_coverage_routes_only_that_member_and_refuses_alias_overlaps](tests/WorklistTests.cs). |
| Proposed starting rank, accepted by Colleen as reasonable: equal weight per distinct open CBP/GSD, descending, then ascending ID. No risk weight was agreed. | [Ranked SQL](src/Storage/MemberQueries.cs) and [Two_gaps_beat_high_risk_then_a_qualifying_claim_restores_the_id_tie_break](tests/WorklistTests.cs). |

**Hand-worked example:** A has the lower ID, tier 4 and CBP open (score 1). B is tier 1 with CBP and GSD (score 2), so B comes first. A qualifying CBP claim on B leaves GSD only. Both now score 1, so A comes first.

## Data issues, assumptions and limits

### Corvana v2

- [The sample](fixtures/members_v2_overlap.json) has envelope-level `schema_version: 2` and no `snapshot_date` or `page_size`. The [adapter](src/Feeds/CorvanaV2.cs) validates nested fields and UTC `source_updated_at`. Use that instant per explicit field versus v1 snapshot midnight UTC. An unchanged event's canonical fingerprint excludes transport version; the database retains first-source provenance. All four overlaps disagree on birth year and one on sex. Per Colleen, normalized Corvana ID is authoritative; flag demographics for review, don't create new people.
- `DENIED` and v1 `revoked` are absolute stops, even when older. `DECEASED` also persists. One older denial beats newer v1 unknown; a newer grant cannot lift an earlier revocation. `UNSPECIFIED` means unknown, not denied. **Assumption:** `DISENROLLED` remains searchable but is excluded from outreach. Missing or malformed v2 consent or bad timestamps quarantine the row and hold its known ID. An undated rejection requires verified manual repair.
- All five v2 numbers have seven digits. Never invent an area code or fall back to a superseded number. The latest explicit unusable number blocks phone only. None of the five passes precontact. Newest outreach time wins independently of source time, with offsets normalized to UTC; `left_voicemail` maps to `voicemail`. Null contact preserves history.
- Within a measure year, a v2 `closed` state closes a gap even without a claim. A later explicit `open` reopens it. At equal timestamps, closed wins. A qualifying claim on or after the latest opening's UTC date wins, even if received later. **Assumption:** omission, null and empty arrays preserve prior measures. Recalculate priority only after reconciliation.
- [Hosted upgrade](https://github.com/choubeyamal23/highland-bluff-ingestion/commit/2aa632c51f4870459137ec23c4ebf25ec5d3e072): on the populated tenant with v1 off, five new v2 facts, eight existing claims, zero rejections, one saved outcome retained. Repeat: 13 duplicates, zero changes. An isolated local upgrade from the published v1 binary also retained an active override and its outcome across pause/resume.

### Original v1 and shared rules

- [The supplied dictionary](fixtures/metadata.json) describes v1, 50-row page traversal, bearer authentication and a 5 requests/second vendor limit. The `.example` host is not live. No source token or network fetch is needed. The adapter verifies the version, paging contract and field names. Sharing that budget across feeds is a kickoff assumption, implemented in the HTTP transport. The separate inbound bootstrap limiter is 10 exchanges per 10 seconds.
- The [three](fixtures/members_page_1.json) [member](fixtures/members_page_2.json) [pages](fixtures/members_page_3.json) contain 50, 50, 15 rows dated 2026-12-21 and 115 distinct IDs. Thirty phones are shared across 74 IDs; even phone plus year is not unique. Three pairs have a matching configured name family, exact folded surname, birth year and normalized phone. Only unique compatible pairs link automatically. The ordinal minimum alias is the golden ID. Ambiguity holds affected candidates for review. Source facts and versioned links remain in PostgreSQL.
- One linked pair has two different managers at the same effective time. It is revoked, so it never appears on the list. In general, a latest-time conflict leaves the base assignment empty and flags `base_routing_conflict` for review, without removing otherwise eligible people. Case-only differences agree. Active temporary coverage routes the member until expiry; a newer explicit assignment resolves the base conflict.
- IDs are trimmed and uppercased at boundaries. Tenant, feed and canonical content identify a fact; normalized sets, equivalent UTC offsets and JSON ordering don't create changes. A committed `running` receipt precedes the atomic evidence, version, link and result transaction. On rollback, the receipt records a safe failure code when PostgreSQL is available; the next writer marks abandoned attempts `interrupted`.
- A bad row is quarantined with protected evidence and a safe code; a known alias limits the hold. Recover with a clean import of the affected version at least as recent as the rejection. Member recovery requires explicit consent and enrollment evidence, not just a familiar ID. Unmatched claims remain evidence, not guessed matches.
- Independently valid revocation or death signals survive rejected rows, an interrupted chain and subsequent omission. They never publish unrelated fields or create a person on their own. Page replay requires a completed full snapshot even if claims failed. A rejected wrong-number observation blocks the observed number without supplying a matching key. An incomplete member chain can revoke permission, retain unknown consent or invalidate an old phone, never grant permission or authorize a replacement number. An approved pair remains linked when a new candidate collides, but both the pair and newcomer are held until explicitly distinguished.
- A withheld, previously unseen alias carrying a stop can block a matching existing candidate through the full name-family, surname, year and phone comparison key. This does not add an alias, publish new demographics or transfer consent. An omitted alias stays unresolved; a shared phone alone never triggers this hold.
- Pre-upgrade unresolved dead letters are marked `legacy_review_required`; replay alone cannot prove the old handler retained every stop. Keep them held pending an authorized source review and controlled database repair. The compact worklist projection is version-stamped: an old writer's missing or outdated card falls back to the current version, never an older card.
- V1 lacks a general update timestamp. Use snapshot midnight UTC for member fields; latest explicit ordinary value wins, null preserves, restrictive ties win, then a stable content digest. `last_contact_at` dates outreach only. Eighteen rows lack a contact pair; two UTC contact dates exceed the snapshot date and are retained and flagged. The observed integer risk tiers 1-4 are not a contractual bound or a score. An unparseable optional tier is flagged.
- [Eight claims](fixtures/recent_claims.json), four serviced after the snapshot, include no stable claim ID or reversal field. [Configured rules](src/appsettings.json) use 2026 **service date**, not receipt or machine time. Only direct CBP and GSD codes qualify: one CBP and three GSD closures, one involving a linked pair. No inference from notes, A1C-LAB, FLU or AWV. The tested extension accepts `claim_id` and `reverses_claim_id`: remove only the referenced evidence; reopen only without another effective closure. Conflicts are held.
- **Conservative channel assumption:** block automated phone outreach for unknown consent without treating it as opt-out. No alternate permission is inferred. Check immediately before outreach; there is no atomic transaction with an external dialer.
- Language is the latest explicit preference; missing or non-English is flagged. Routing is not authorization. Cooldowns default off (`Policy:CooldownHours`).
- **Historical v1 smoke:** [ingest revision](https://github.com/choubeyamal23/highland-bluff-ingestion/commit/d3e59be53733266c76be1b3993fc964e4ab67e74) inserted 115 member facts and eight claims. Page 2/full replay: 50/123 duplicates, zero changed. Before linking there were 97 non-revoked source candidates; after linking, 95 listed (40 two-gap, 55 one-gap). Four of 12 wrong numbers overlapped 24 consent reviews, leaving 63 phone-permitted. [Read revision](https://github.com/choubeyamal23/highland-bluff-ingestion/commit/445b9ecb788180cf95b83b64f53df670e0b9e6b0) matched the independent order across six managers. Only v2 includes a deceased example.
- **Hosted sandbox check:** [e0e4897](https://github.com/choubeyamal23/highland-bluff-ingestion/commit/e0e48971cf2306a60af3f3e07d0e928cbce7af45) started two empty sessions. Both independently loaded 112 golden records and listed 95. One synthetic opt-out plus its retry persisted once in A, denied the stale precontact check and lowered A to 94; B remained at 95 with zero outcomes.

**Cuts:** no live feed, incremental watermark, external contact delivery, worklist UI, production identity provider, automated escalations or clinical inference. This is a synthetic-data exercise, not production clearance. A shared operator credential identifies the practice role, not individual staff. Database access and hosting/proxy logs need separate operational controls; application logging excludes paths, payloads, identifiers and secrets.

## Failure signals, actions and costs

| Signal | Action and trade-off |
|---|---|
| Local Docker first import on Dec 28: snapshot age 663,340 s vs 0.228 s to persist it. | Ask the source for a fresher export. More workers cost compute but cannot fix upstream age. |
| After the overlap: zero active dead letters, three held safety conflicts. | Investigate and replay corrected evidence, never auto-release opt-outs or death. Staff review and retained evidence cost time and storage; unrelated work continues. |
| Measured read p95 vs 200 ms, below. | Inspect plans, bound page work and pool contention. Compact records and indexes trade write and disk cost for fewer reads. |
| **Proposed live telemetry:** rising upstream 429 fraction or oldest queued page age. | The HTTP reader already backs off on throttling. For a distributed queue, pause producers at high water and add fair worker capacity only if processing lags, trading compute and queue retention against freshness. |

## Local read benchmark

`dotnet run -c Release --project .\bench\Highland.Bench.csproj -- 52000` starts disposable PostgreSQL, generates synthetic **read projections**, runs the actual bearer-protected HTTP paths over loopback and tears down the database. It never targets Railway or imports real data. The `5000000` size requires substantial local resources; allow at least 35 GiB free on the host and Docker volume. The harness stops seeding at 24 GiB of database data, below 20 GiB host free space on the large run, or after 30 minutes.

Windows ARM64, Snapdragon X 12-core, .NET 10.0.16 Release; Docker Desktop PostgreSQL 17.11 ARM64 capped at six CPUs and 10 GiB. The client and Kestrel share a process. 100 closed-loop clients cycle equally through random lookup, 50-row manager worklist and random precontact. Worklist requests now mix first pages (30%), deep score-two (30%) and score-one (20%) cursors, single-row (10%) and empty teams (10%). Five-second warm-up, then 30 seconds plus outstanding requests. Client p95 is nearest-rank on successful HTTP responses only; invalid shapes and errors count as failures. The command exits nonzero on any error or measured p95 at or above 200 ms, including page subgroups. This tests warm reads, not ingest, concurrent writes, WAN, TLS, failover or upstream freshness.

Baseline on [e0e4897](https://github.com/choubeyamal23/highland-bluff-ingestion/commit/e0e48971cf2306a60af3f3e07d0e928cbce7af45), 52,000 rows and six managers: lookup 497.69 ms, worklist 3,937.35 ms, precontact 504.73 ms p95. 5,227 successes in 31.29 s (167.0/s), zero failures. This **missed** the 200 ms target. The deep manager plan read 5,807 version bodies before limiting the page.

The [revised path](https://github.com/choubeyamal23/highland-bluff-ingestion/commit/24db4ebef498a0c4f54fab18032222ddb52254e9) shares one scoped connection with the bearer check. It seeks by manager and rank, merges bounded base and temporary assignments, and reads version-checked compact cards instead of joining full evidence histories. The expanded 52,000-row run (six base managers, six temporary assignments) passed with 37,203 successful requests in 30.12 s, 1,235.3/s and zero errors. Measured p95: lookup **189.34 ms**, worklist **192.03 ms**, precontact **189.39 ms**. Worklist subgroups: first 197.31, score-two 193.48, score-one 190.76, sparse 186.27, empty 190.95 ms. The baseline used first and score-two pages only, so the mixes differ. Margin is small and host contention matters. The 5M trial was stopped during seeding because local disk contention blocked other validation; **no 5M latency was measured**.

## Architecture at 5 million records per tenant

Today the fixture importer serializes writers per tenant and rebuilds from that tenant's evidence in memory, publishing changed rows atomically. PostgreSQL gives transactions, unique replay keys, indexed reads and durable history. It costs write amplification, index storage, vacuum work and a primary write bottleneck; whole-tenant rebuilds and one lock per tenant do not scale.

For roughly 120 feeds, land encrypted pages in durable storage and enqueue opaque tenant/feed/page references. Checkpoint only after durable acceptance. Use bounded queues, per-tenant fair scheduling, a shared upstream token bucket and high-water pauses. Honor 429 `Retry-After`; use bounded jittered retries for transient failures, dead letters for permanent ones. Isolate lost safety evidence to the affected feed or candidates. At 50 rows/page and five requests/second, even one five-million-row full pull needs at least 20,000 seconds before retries. Track source age separately from queue lag; negotiate change feeds rather than promising real-time snapshots.

Partition by tenant and identity key; idempotent workers lock affected candidate groups, recompute only changed members and publish indexed routing/rank projections with an outbox. Keep current safety checks on the primary; tolerate replica lag only for noncritical reads. Budget for workers, queue retention, evidence storage and replicas before adding caches. The target is p95 below 200 ms for lookup, 50-row worklists and precontact at 100 clients. The hosted fixture smoke is not a five-million-row performance measurement.

## AI usage

GitHub Copilot assisted with stakeholder questions, data profiling, design, C# and SQL, tests, Git operations and Railway setup. AI-assisted review spotted that the first adapter reused a nonblank text validator for phones, rejecting an entire member for a blank number. The fix distinguishes missing from explicitly unusable phones; regression tests check that an old number cannot reappear and the member stays reviewable. Amal conducted the stakeholder chat, challenged the rigid question sequence, relayed decisions, supplied the five exports, started Docker Desktop, and created and authorized the GitHub account and Railway integration.
