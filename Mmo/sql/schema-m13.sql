-- M13: 拍卖竞价（在一口价基础上增加"竞拍模式"）
-- mode: 0 一口价 / 1 竞价；竞价时 price = 起拍价，curBid = 当前最高价（已冻结买家金币）
USE `mmo`;

ALTER TABLE `auction`
  ADD COLUMN `mode`        TINYINT NOT NULL DEFAULT 0,
  ADD COLUMN `buyoutPrice` BIGINT  NOT NULL DEFAULT 0,
  ADD COLUMN `curBid`      BIGINT  NOT NULL DEFAULT 0,
  ADD COLUMN `curBidder`   BIGINT  NOT NULL DEFAULT 0,
  ADD COLUMN `bidCount`    INT     NOT NULL DEFAULT 0,
  ADD KEY `idx_mode_end` (`mode`, `expireAt`);
