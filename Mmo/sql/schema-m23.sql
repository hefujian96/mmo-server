-- Apply once after m22 with Trade and Data writes stopped.
USE `mmo`;
-- Existing closed auctions cannot be reliably linked by title, amount or time.
ALTER TABLE auction
    ADD COLUMN deliveryTracked TINYINT NOT NULL DEFAULT 0,
    ADD COLUMN sellerMailId BIGINT NULL,
    ADD COLUMN buyerMailId BIGINT NULL;
ALTER TABLE auction ALTER COLUMN deliveryTracked SET DEFAULT 1;
