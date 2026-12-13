-- Before upgrading Life, Base and Data. Existing ownership is preserved.
USE `mmo`;
ALTER TABLE player_life
    ADD COLUMN commandId VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NULL,
    ADD COLUMN ticketTid INT NULL,
    ADD UNIQUE KEY uk_life_command (pid, commandId);
