-- M7: P1 社交闭环 —— 好友备注 + 社交黑名单
-- 说明：用独立表而不是 ALTER friend，保证迁移脚本可重复执行。
USE `mmo`;

-- 好友备注（只有"备注者"能看到）
CREATE TABLE IF NOT EXISTS `friend_remark` (
  `pid`       BIGINT      NOT NULL,
  `friendPid` BIGINT      NOT NULL,
  `remark`    VARCHAR(32) NOT NULL DEFAULT '',
  `updatedAt` BIGINT      NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`, `friendPid`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- 社交黑名单：屏蔽好友申请 / 公会邀请 / 陌生人私聊入口（与聊天的私聊屏蔽是两套）
CREATE TABLE IF NOT EXISTS `social_block` (
  `pid`       BIGINT NOT NULL,
  `targetPid` BIGINT NOT NULL,
  `createdAt` BIGINT NOT NULL DEFAULT 0,
  PRIMARY KEY (`pid`, `targetPid`),
  KEY `idx_target` (`targetPid`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
