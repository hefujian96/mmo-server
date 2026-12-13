-- M16 在升级 Data、Base 和各玩法进程前执行。历史 player_daily、dungeon_daily 保留。
USE `mmo`;
CREATE TABLE reward_order (
    commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    pid BIGINT NOT NULL,
    claimKey VARCHAR(96) CHARACTER SET ascii COLLATE ascii_bin NULL,
    dayKey VARCHAR(32) NOT NULL,
    dungeonId INT NOT NULL DEFAULT 0,
    ordinal INT NOT NULL DEFAULT 0,
    payload BLOB NOT NULL,
    status TINYINT NOT NULL DEFAULT 0 COMMENT '0 pending, 1 granted, 2 rejected',
    attempts INT NOT NULL DEFAULT 0,
    retryAt BIGINT NOT NULL,
    createdAt BIGINT NOT NULL,
    PRIMARY KEY (commandId),
    UNIQUE KEY uk_reward_claim (pid, claimKey),
    KEY idx_retry (status, retryAt)
) ENGINE=InnoDB;
