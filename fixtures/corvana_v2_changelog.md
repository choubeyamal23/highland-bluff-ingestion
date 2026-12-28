# Corvana Health Cloud: Member Export v2

**Synthetic data. Do not use real data.**

## Timing
- v2 is live now. v1 is decommissioned **2026-12-28 00:00 UTC**.
- During the overlap, both exports are published. A member may appear in both.

## Field mapping (v1 → v2)
| v1 | v2 |
|---|---|
| mbr_id | member_id |
| first_name / last_name | name.given / name.family |
| preferred_language | lang (ISO 639-1, e.g. `en`, `es`) |
| risk_tier | risk.tier (integer, unchanged scale) |
| open_gaps | gaps (array of objects `{measure, status}`; status `open` or `closed`) |
| last_contact_at | last_contact.ts (always UTC, `Z`) |
| last_contact_outcome | last_contact.outcome |
| outreach_consent | consent.outreach (`GRANTED` / `DENIED` / `UNSPECIFIED`) |
| enrollment_status | status (`ACTIVE` / `DECEASED` / `DISENROLLED`) |
| — | source_updated_at (new, UTC) |
| — | schema_version (`2`) |

Unchanged: sex, birth_year, phone, care_manager.

Pagination envelope unchanged.