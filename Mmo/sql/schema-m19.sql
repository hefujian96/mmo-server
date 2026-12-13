-- M19. Apply once with Trade, Base and Data writes stopped.
USE `mmo`;
CREATE TABLE bid_order (
    commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    pid BIGINT NOT NULL,
    auctionId BIGINT NOT NULL,
    price BIGINT NOT NULL,
    previousBidder BIGINT NOT NULL,
    previousBid BIGINT NOT NULL,
    previousCount INT NOT NULL,
    payload BLOB NOT NULL,
    status TINYINT NOT NULL DEFAULT 0 COMMENT '0 pending, 1 charged, 2 rejected',
    attempts INT NOT NULL DEFAULT 0,
    createdAt BIGINT NOT NULL,
    finishedAt BIGINT NULL,
    PRIMARY KEY (commandId),
    KEY idx_bid_outstanding (status, createdAt),
    KEY idx_bid_lot (auctionId, previousCount)
) ENGINE=InnoDB;
