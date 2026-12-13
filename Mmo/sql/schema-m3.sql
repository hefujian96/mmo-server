-- M3: 数据可信化
-- 物品流水 + 玩家快照
-- ASCII only（mysql 客户端打不开中文路径）

USE `mmo`;

-- 资产变更流水（只追加，不修改）
CREATE TABLE IF NOT EXISTS `item_log` (
  `id`         BIGINT AUTO_INCREMENT PRIMARY KEY,
  `traceId`    VARCHAR(32)  NOT NULL DEFAULT '',
  `playerId`   BIGINT       NOT NULL,
  `op`         TINYINT      NOT NULL,
  `instanceId` BIGINT       NOT NULL DEFAULT 0,
  `tid`        INT          NOT NULL DEFAULT 0,
  `deltaNum`   INT          NOT NULL DEFAULT 0,
  `deltaCoin`  BIGINT       NOT NULL DEFAULT 0,
  `reason`     VARCHAR(64)  NOT NULL DEFAULT '',
  `createdAt`  BIGINT       NOT NULL,
  KEY `idx_player_time` (`playerId`, `createdAt`),
  KEY `idx_trace` (`traceId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 玩家全量快照（回档用）
CREATE TABLE IF NOT EXISTS `player_snapshot` (
  `id`        BIGINT AUTO_INCREMENT PRIMARY KEY,
  `batchId`   VARCHAR(32) NOT NULL,
  `playerId`  BIGINT      NOT NULL,
  `payload`   BLOB        NOT NULL,
  `createdAt` BIGINT      NOT NULL,
  KEY `idx_batch` (`batchId`),
  KEY `idx_player_time` (`playerId`, `createdAt`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 幂等表：DataService 重试去重
CREATE TABLE IF NOT EXISTS `data_version` (
  `k`       VARCHAR(64) NOT NULL,
  `v`       BIGINT      NOT NULL DEFAULT 0,
  PRIMARY KEY (`k`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
-- 装备位（玩家 → 槽位 → 物品实例）
CREATE TABLE IF NOT EXISTS `player_equip` (
  `playerId`   BIGINT  NOT NULL,
  `slot`       TINYINT NOT NULL,
  `instanceId` BIGINT  NOT NULL,
  PRIMARY KEY (`playerId`, `slot`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;