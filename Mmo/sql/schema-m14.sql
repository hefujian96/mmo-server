-- 在升级 Data / Base 前执行一次。旧版本不得与新版并行写同一玩家。
USE `mmo`;
ALTER TABLE player ADD COLUMN assetVersion BIGINT NOT NULL DEFAULT 0;
CREATE TABLE asset_command (
    playerId BIGINT NOT NULL,
    commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    method INT NOT NULL,
    requestHash BINARY(32) NOT NULL,
    resultCode INT NOT NULL,
    resultPayload BLOB NOT NULL,
    assetVersion BIGINT NOT NULL,
    createdAt BIGINT NOT NULL,
    PRIMARY KEY (playerId, commandId),
    KEY idx_asset_created (createdAt)
) ENGINE=InnoDB;

ALTER TABLE item_log
    ADD COLUMN commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
    ADD COLUMN entryNo INT NULL,
    ADD UNIQUE KEY uk_asset_entry (playerId, commandId, entryNo);
