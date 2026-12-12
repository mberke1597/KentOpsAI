-- Scenario for SqlApprovedViewTests (runs only when KENTOPS_TEST_PG is set).
-- Runs inside a transaction that the test rolls back. {{DIM}} is replaced by the column dimension of knowledge_chunks.
-- Cards: sql-draft (draft), sql-rejected (rejected), sql-superseded (v1 superseded, v2 approved), sql-approved (approved).
-- Expected visibility in agent_views.v_approved_knowledge: only (sql-superseded, 2) and (sql-approved, 1).

INSERT INTO skill_cards (id, latest_version, status, title, team, service_type, created_by, created_at, updated_at) VALUES
  ('sql-draft',      1, 'draft',    'Taslak',        'odeme', 'api', 'test', now(), now()),
  ('sql-rejected',   1, 'rejected', 'Reddedilen',    'odeme', 'api', 'test', now(), now()),
  ('sql-superseded', 2, 'approved', 'Yeni sürüm',    'odeme', 'api', 'test', now(), now()),
  ('sql-approved',   1, 'approved', 'Onaylanan',     'odeme', 'api', 'test', now(), now());

INSERT INTO skill_card_versions (card_id, version, status, body, revision, created_at, updated_at) VALUES
  ('sql-draft',      1, 'draft',      '{}', 0, now(), now()),
  ('sql-rejected',   1, 'rejected',   '{}', 0, now(), now()),
  ('sql-superseded', 1, 'superseded', '{}', 0, now(), now()),
  ('sql-superseded', 2, 'approved',   '{}', 0, now(), now()),
  ('sql-approved',   1, 'approved',   '{}', 0, now(), now());

INSERT INTO knowledge_chunks (source_type, source_id, version, chunk_index, team, text, content_hash, embedding, metadata, created_at)
SELECT 'skill_card', x.id, x.v, 0, 'odeme', x.id || ' v' || x.v,
       md5(x.id || ':' || x.v::text),
       ('[' || array_to_string(array_fill(0.1::text, ARRAY[{{DIM}}]), ',') || ']')::vector,
       '{}'::jsonb, now()
FROM (VALUES ('sql-draft', 1), ('sql-rejected', 1), ('sql-superseded', 1), ('sql-superseded', 2), ('sql-approved', 1))
     AS x(id, v);
