-- Dedicated connection after m24. Set @restore_pid and @restore_command to an exact receipt.
-- A missing or corrupt payload must never clear the archive marker.
START TRANSACTION;
UPDATE asset_command a
JOIN asset_payload_archive h ON a.playerId=h.playerId AND a.commandId=h.commandId
SET a.resultPayload=h.resultPayload, a.archiveHash=NULL
WHERE a.playerId=@restore_pid AND a.commandId=@restore_command
  AND a.archiveHash=UNHEX(SHA2(h.resultPayload,256));
SELECT ROW_COUNT() AS restored;
DELETE h FROM asset_payload_archive h
JOIN asset_command a ON a.playerId=h.playerId AND a.commandId=h.commandId
WHERE a.playerId=@restore_pid AND a.commandId=@restore_command
  AND a.archiveHash IS NULL AND a.resultPayload=h.resultPayload;
COMMIT;
