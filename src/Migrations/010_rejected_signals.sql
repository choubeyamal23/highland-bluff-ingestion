ALTER TABLE evidence DROP CONSTRAINT evidence_feed_check;
ALTER TABLE evidence ADD CONSTRAINT evidence_feed_check CHECK (feed IN ('members', 'claims', 'safety', 'channel'));

-- Pre-upgrade rejected payloads did not reliably preserve all restrictive signals.
ALTER TABLE quarantine ADD COLUMN legacy_review_required boolean NOT NULL DEFAULT false;
UPDATE quarantine SET legacy_review_required = true WHERE recovered_at IS NULL;
