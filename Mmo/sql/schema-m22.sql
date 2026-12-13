-- Apply once with Trade, Base and Data writes stopped. Requires m21.
USE `mmo`;
ALTER TABLE trade_order
    MODIFY COLUMN kind ENUM('sell','buy','send','claim') NOT NULL,
    ADD COLUMN claimOrderId VARCHAR(60) CHARACTER SET ascii COLLATE ascii_bin NULL,
    ADD KEY idx_claim_batch (pid,claimOrderId);

-- A zero mailId denotes ClaimAll. Empty snapshots are final too.
CREATE TABLE mail_claim_batch (
    pid BIGINT NOT NULL,
    orderId VARCHAR(60) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    mailId BIGINT NOT NULL,
    expected TINYINT UNSIGNED NOT NULL,
    createdAt BIGINT NOT NULL,
    PRIMARY KEY (pid,orderId)
) ENGINE=InnoDB;
