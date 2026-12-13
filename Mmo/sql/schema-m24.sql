-- Apply once after m23. Retain the original primary key, request hash and result indefinitely.
USE `mmo`;
ALTER TABLE asset_command ADD COLUMN archiveHash BINARY(32) NULL;
CREATE TABLE asset_payload_archive (
    playerId BIGINT NOT NULL,
    commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    resultPayload BLOB NOT NULL,
    archivedAt BIGINT NOT NULL,
    PRIMARY KEY (playerId,commandId),
    CONSTRAINT fk_payload_receipt FOREIGN KEY (playerId,commandId)
        REFERENCES asset_command (playerId,commandId)
) ENGINE=InnoDB;
