-- M11: P2 Dungeon 服务 —— 副本每日进度
-- used = 今天进了几次，settled = 已结算几次（两者分开才能防重复领奖）
USE `mmo`;

CREATE TABLE IF NOT EXISTS `dungeon_daily` (
  `pid`       BIGINT      NOT NULL,
  `dungeonId` INT         NOT NULL,
  `day`       VARCHAR(16) NOT NULL,
  `used`      INT         NOT NULL DEFAULT 0,
  `settled`   INT         NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`, `dungeonId`, `day`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
