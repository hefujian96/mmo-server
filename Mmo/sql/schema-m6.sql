-- M6: P0 每日标记（签到 / 每日首登）
-- 一张表两用：dayKey 形如 "sign:2026-12-11" / "login:2026-12-11"
-- 主键 (pid, dayKey) 天然幂等：INSERT IGNORE 返回 0 就代表今天已经领过。
USE `mmo`;

CREATE TABLE IF NOT EXISTS `player_daily` (
  `pid`    BIGINT      NOT NULL,
  `dayKey` VARCHAR(32) NOT NULL,
  `at`     BIGINT      NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`, `dayKey`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
