-- ops_core 0002（o3b）：控制台稽核加不可重用的事件識別碼。
-- 版本清單在 ops_anon，稽核在 ops_core，不能同一個交易：版本異動與待送稽核（ops_anon.audit_pending）同一批寫，
-- 之後補送到這裡；補送可能重試或並行，以 event_id 去重（審查 M8 r2）。直接寫進來的稽核（登入、設定）沒有 event_id。
-- 編號：0001 檔頭寫「0002 留給 o3c」，o3b 先用掉，o3c 順延 0003、O4 順延 0004（設計 §19）。
ALTER TABLE console_audit ADD COLUMN event_id TEXT;
CREATE UNIQUE INDEX console_audit_event ON console_audit (event_id) WHERE event_id IS NOT NULL;
