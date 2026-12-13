-- M8: P1 Shop 服务 —— 订单表
-- 为什么独立表：碰资产的操作必须有自己的账（对账 / 回滚 / 限购统计）
USE `mmo`;

CREATE TABLE IF NOT EXISTS `shop_order` (
  `id`        BIGINT      NOT NULL AUTO_INCREMENT,
  `pid`       BIGINT      NOT NULL,
  `tid`       INT         NOT NULL,
  `num`       INT         NOT NULL,
  `cost`      BIGINT      NOT NULL,
  `trace`     VARCHAR(64) NOT NULL DEFAULT '',
  `createdAt` BIGINT      NOT NULL DEFAULT 0,
  PRIMARY KEY (`id`),
  KEY `idx_pid_day` (`pid`, `createdAt`),
  KEY `idx_tid` (`tid`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
