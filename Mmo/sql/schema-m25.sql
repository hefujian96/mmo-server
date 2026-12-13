-- 切换前排空旧 Base 和 Data 写入。原 posVersion 保留给存量行及监控。
USE `mmo`;
ALTER TABLE player
    ADD COLUMN posEpoch BIGINT NOT NULL DEFAULT 0,
    ADD COLUMN posSeq BIGINT NOT NULL DEFAULT 0;
