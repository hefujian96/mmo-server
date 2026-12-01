-- M4: 全局服务（公会 / 好友 / 拍卖 / 邮件 / 交易流水）
USE `mmo`;

CREATE TABLE IF NOT EXISTS `guild` (
  `id`        BIGINT AUTO_INCREMENT PRIMARY KEY,
  `name`      VARCHAR(32) NOT NULL UNIQUE,
  `level`     INT NOT NULL DEFAULT 1,
  `exp`       BIGINT NOT NULL DEFAULT 0,
  `notice`    VARCHAR(255) DEFAULT '',
  `leaderPid` BIGINT NOT NULL,
  `memberCnt` INT NOT NULL DEFAULT 0,
  `createdAt` BIGINT NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `guild_member` (
  `gid`          BIGINT NOT NULL,
  `pid`          BIGINT NOT NULL,
  `name`         VARCHAR(32) NOT NULL DEFAULT '',
  `position`     TINYINT NOT NULL DEFAULT 0,
  `joinAt`       BIGINT NOT NULL DEFAULT 0,
  `contribution` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`gid`, `pid`),
  KEY `idx_pid` (`pid`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `friend` (
  `pid`       BIGINT NOT NULL,
  `friendPid` BIGINT NOT NULL,
  `createdAt` BIGINT NOT NULL,
  PRIMARY KEY (`pid`, `friendPid`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `mail` (
  `id`         BIGINT AUTO_INCREMENT PRIMARY KEY,
  `toPid`      BIGINT NOT NULL,
  `fromPid`    BIGINT NOT NULL DEFAULT 0,
  `title`      VARCHAR(64) NOT NULL DEFAULT '',
  `content`    VARCHAR(1024) NOT NULL DEFAULT '',
  `attachment` BLOB NULL,
  `status`     TINYINT NOT NULL DEFAULT 0,
  `expireAt`   BIGINT NOT NULL DEFAULT 0,
  `createdAt`  BIGINT NOT NULL,
  KEY `idx_to_status` (`toPid`, `status`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `auction` (
  `id`         BIGINT AUTO_INCREMENT PRIMARY KEY,
  `sellerPid`  BIGINT NOT NULL,
  `instanceId` BIGINT NOT NULL,
  `tid`        INT NOT NULL DEFAULT 0,
  `num`        INT NOT NULL DEFAULT 1,
  `price`      BIGINT NOT NULL,
  `itemBucket` TINYINT NOT NULL DEFAULT 0,
  `status`     TINYINT NOT NULL DEFAULT 0,
  `expireAt`   BIGINT NOT NULL,
  `buyerPid`   BIGINT NOT NULL DEFAULT 0,
  `createdAt`  BIGINT NOT NULL,
  KEY `idx_bucket_status_price` (`itemBucket`, `status`, `price`),
  KEY `idx_expire` (`expireAt`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `trade_log` (
  `id`        BIGINT AUTO_INCREMENT PRIMARY KEY,
  `traceId`   VARCHAR(32) NOT NULL DEFAULT '',
  `pid`       BIGINT NOT NULL,
  `opType`    TINYINT NOT NULL,
  `refId`     BIGINT NOT NULL DEFAULT 0,
  `deltaCoin` BIGINT NOT NULL DEFAULT 0,
  `detail`    BLOB NULL,
  `createdAt` BIGINT NOT NULL,
  KEY `idx_pid_time` (`pid`, `createdAt`),
  UNIQUE KEY `uk_trace_op` (`traceId`, `opType`, `refId`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
