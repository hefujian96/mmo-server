-- M10: P2 Battle 服务 —— 异步竞技场
USE `mmo`;

-- 竞技场积分/胜负
CREATE TABLE IF NOT EXISTS `battle_score` (
  `pid`       BIGINT NOT NULL,
  `score`     INT    NOT NULL DEFAULT 0,
  `wins`      INT    NOT NULL DEFAULT 0,
  `losses`    INT    NOT NULL DEFAULT 0,
  `updatedAt` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`),
  KEY `idx_score` (`score`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 每日挑战次数（自然日一行）
CREATE TABLE IF NOT EXISTS `battle_daily` (
  `pid`  BIGINT      NOT NULL,
  `day`  VARCHAR(16) NOT NULL,
  `used` INT         NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`, `day`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 战报（只写不读也行，排障/客户端展示用）
CREATE TABLE IF NOT EXISTS `battle_record` (
  `id`          BIGINT   NOT NULL AUTO_INCREMENT,
  `pid`         BIGINT   NOT NULL,
  `opponentPid` BIGINT   NOT NULL,
  `win`         TINYINT  NOT NULL DEFAULT 0,
  `delta`       INT      NOT NULL DEFAULT 0,
  `log`         VARCHAR(128) NOT NULL DEFAULT '',
  `createdAt`   BIGINT   NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  KEY `idx_pid` (`pid`, `createdAt`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
