ALTER TABLE evidence DROP CONSTRAINT evidence_feed_check;
ALTER TABLE evidence ADD CONSTRAINT evidence_feed_check CHECK (feed IN ('members', 'claims', 'safety'));
