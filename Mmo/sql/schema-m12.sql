-- M12: P2 Home 服务 —— 家园
USE `mmo`;

-- 家园等级/经验/被拜访次数
CREATE TABLE IF NOT EXISTS `player_home` (
  `pid`    BIGINT NOT NULL,
  `level`  INT    NOT NULL DEFAULT 1,
  `exp`    BIGINT NOT NULL DEFAULT 0,
  `visits` INT    NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 已摆放家具（位置可改）
CREATE TABLE IF NOT EXISTS `home_furniture` (
  `pid`         BIGINT NOT NULL,
  `furnitureId` INT    NOT NULL,
  `x`           FLOAT  NOT NULL DEFAULT 0,
  `z`           FLOAT  NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`, `furnitureId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
