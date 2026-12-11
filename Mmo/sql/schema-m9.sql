-- M9: P1 Life 服务 —— 时装 / 坐骑 / 宠物
-- 一行 = 玩家拥有的一个条目；equipped 是冗余标记（同一 kind 只允许一行为 1）
USE `mmo`;

CREATE TABLE IF NOT EXISTS `player_life` (
  `pid`      BIGINT NOT NULL,
  `kind`     INT    NOT NULL,          -- 1 时装 / 2 坐骑 / 3 宠物
  `itemId`   INT    NOT NULL,
  `equipped` TINYINT NOT NULL DEFAULT 0,
  `since`    BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`, `kind`, `itemId`),
  KEY `idx_pid_kind` (`pid`, `kind`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
