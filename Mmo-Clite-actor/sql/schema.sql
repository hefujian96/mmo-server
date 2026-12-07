-- MMO M1 schema (MySQL 8.0)
-- ASCII only on purpose: the mysql client cannot open files under non-ASCII paths,
-- so this file is kept ASCII-safe and copied to %TEMP% before being sourced.

CREATE DATABASE IF NOT EXISTS `mmo`
  DEFAULT CHARACTER SET utf8mb4
  DEFAULT COLLATE utf8mb4_general_ci;

USE `mmo`;

-- ---------------------------------------------------------------- account
CREATE TABLE IF NOT EXISTS `account` (
  `id`        BIGINT      NOT NULL AUTO_INCREMENT,
  `name`      VARCHAR(64) NOT NULL,
  `createdAt` BIGINT      NOT NULL,
  PRIMARY KEY (`id`),
  UNIQUE KEY `uk_name` (`name`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- ---------------------------------------------------------------- player
CREATE TABLE IF NOT EXISTS `player` (
  `id`             BIGINT      NOT NULL AUTO_INCREMENT,
  `accountId`      BIGINT      NOT NULL,
  `name`           VARCHAR(32) NOT NULL,
  `job`            TINYINT     NOT NULL DEFAULT 1,
  `level`          INT         NOT NULL DEFAULT 1,
  `exp`            BIGINT      NOT NULL DEFAULT 0,
  `hp`             INT         NOT NULL DEFAULT 100,
  `maxHp`          INT         NOT NULL DEFAULT 100,
  `mp`             INT         NOT NULL DEFAULT 50,
  `maxMp`          INT         NOT NULL DEFAULT 50,
  `ucoin`          BIGINT      NOT NULL DEFAULT 0,
  `mapId`          INT         NOT NULL DEFAULT 1,
  `posX`           FLOAT       NOT NULL DEFAULT 0,
  `posZ`           FLOAT       NOT NULL DEFAULT 0,
  `equippedWeapon` BIGINT      NOT NULL DEFAULT 0,
  `updatedAt`      BIGINT      NOT NULL,
  PRIMARY KEY (`id`),
  KEY `idx_account` (`accountId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- ---------------------------------------------------------------- item
CREATE TABLE IF NOT EXISTS `item_instance` (
  `id`         BIGINT       NOT NULL,
  `ownerId`    BIGINT       NOT NULL,
  `tid`        INT          NOT NULL,
  `num`        INT          NOT NULL DEFAULT 1,
  `strengthen` INT          NOT NULL DEFAULT 0,
  `bound`      TINYINT      NOT NULL DEFAULT 0,
  `affixes`    VARBINARY(256) NULL,
  `updatedAt`  BIGINT       NOT NULL,
  PRIMARY KEY (`id`),
  KEY `idx_owner` (`ownerId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
