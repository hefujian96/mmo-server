-- 进度/位置的单调版本：写库带 `WHERE colversion < @v`，旧快照（重试/回刷）不会覆盖新数据。
-- 在升级 Base 前执行一次。
USE `mmo`;

ALTER TABLE player ADD COLUMN progressVersion BIGINT NOT NULL DEFAULT 0;
ALTER TABLE player ADD COLUMN posVersion BIGINT NOT NULL DEFAULT 0;
