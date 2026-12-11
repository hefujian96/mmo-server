-- M5: 公会/好友 申请流（包 2）
-- 说明：这两个表只能通过 Mmo.Server.Global 的 GlobalDb 访问；
--       重复执行是安全的（CREATE TABLE IF NOT EXISTS）。
USE `mmo`;

CREATE TABLE IF NOT EXISTS `guild_apply` (
  `gid`       BIGINT      NOT NULL,
  `pid`       BIGINT      NOT NULL,
  `name`      VARCHAR(32) NOT NULL DEFAULT '',
  `level`     INT         NOT NULL DEFAULT 1,
  `createdAt` BIGINT      NOT NULL DEFAULT 0,
  PRIMARY KEY (`gid`, `pid`),
  KEY `idx_pid` (`pid`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `friend_apply` (
  `pid`       BIGINT      NOT NULL,
  `targetPid` BIGINT      NOT NULL,
  `name`      VARCHAR(32) NOT NULL DEFAULT '',
  `createdAt` BIGINT      NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`, `targetPid`),
  KEY `idx_target` (`targetPid`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
