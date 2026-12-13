-- M20. Run after all old item writers have stopped.
-- One row per machine. A committed reservation is never handed out again.
USE `mmo`;
CREATE TABLE item_id_clock (
    machineId TINYINT UNSIGNED NOT NULL PRIMARY KEY,
    logicalSecond BIGINT NOT NULL
) ENGINE=InnoDB;

-- An old instance may have a clock ahead of the current host.
INSERT INTO item_id_clock(machineId,logicalSecond)
SELECT ((id >> 14) & 255), MAX(id >> 22)
FROM item_instance WHERE id > 0 GROUP BY ((id >> 14) & 255);
