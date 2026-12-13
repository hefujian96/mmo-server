-- Optional after m24. Dedicated connection, no existing transaction.
-- Set BOTH @before_unix (exclusive) and @min_bytes on that connection. Otherwise this is a no-op.
-- Keep every deduplication key, outcome and request digest in the hot table.
DROP TEMPORARY TABLE IF EXISTS mmo_receipts_to_move;
CREATE TEMPORARY TABLE mmo_receipts_to_move (
    playerId BIGINT NOT NULL,
    commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    PRIMARY KEY(playerId,commandId)
) ENGINE=InnoDB;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
START TRANSACTION;
INSERT INTO mmo_receipts_to_move
SELECT playerId,commandId FROM asset_command
WHERE @before_unix>0 AND @before_unix<UNIX_TIMESTAMP() AND @min_bytes BETWEEN 1 AND 65535
    AND createdAt<@before_unix AND archiveHash IS NULL AND OCTET_LENGTH(resultPayload)>=@min_bytes
ORDER BY createdAt,playerId,commandId LIMIT 256 FOR UPDATE SKIP LOCKED;

INSERT INTO asset_payload_archive (playerId,commandId,resultPayload,archivedAt)
SELECT a.playerId,a.commandId,a.resultPayload,UNIX_TIMESTAMP()
FROM mmo_receipts_to_move m JOIN asset_command a USING(playerId,commandId);

UPDATE mmo_receipts_to_move m
JOIN asset_command a USING(playerId,commandId)
JOIN asset_payload_archive h USING(playerId,commandId)
SET a.archiveHash=UNHEX(SHA2(h.resultPayload,256)), a.resultPayload=X''
WHERE a.archiveHash IS NULL AND a.resultPayload=h.resultPayload;
SELECT ROW_COUNT() AS archived;
COMMIT;
DROP TEMPORARY TABLE mmo_receipts_to_move;
