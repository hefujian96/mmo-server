-- M17 在升级商城和 Data 前执行。历史订单没有命令号，继续计入当日限购。
USE `mmo`;
ALTER TABLE shop_order
    ADD COLUMN commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
    ADD COLUMN delivered INT NULL COMMENT 'actual item quantity including bundle size',
    ADD UNIQUE KEY uk_shop_command (pid, commandId),
    ADD KEY idx_shop_limit (pid, tid, createdAt);
