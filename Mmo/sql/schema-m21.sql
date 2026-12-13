-- M21. Apply once with Trade, Base and Data writes stopped.
USE `mmo`;
CREATE TABLE trade_order (
    pid BIGINT NOT NULL,
    commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    kind ENUM('sell','buy','send') NOT NULL,
    intentHash BINARY(32) NOT NULL,
    payload BLOB NOT NULL,
    auctionId BIGINT NOT NULL,
    mailId BIGINT NOT NULL,
    buyerMailId BIGINT NOT NULL,
    amount BIGINT NOT NULL,
    status TINYINT NOT NULL DEFAULT 0,
    resultCode INT NULL,
    createdAt BIGINT NOT NULL,
    finishedAt BIGINT NULL,
    PRIMARY KEY (pid, commandId),
    KEY idx_trade_pending (status, createdAt)
) ENGINE=InnoDB;
