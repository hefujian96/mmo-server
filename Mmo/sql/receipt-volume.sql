-- Read-only sizing, not a deletion list. Run on a snapshot. No automatic expiry.
-- Buckets describe observed data age, not a policy for how long receipts should remain.
SELECT method, ageBucket, COUNT(*) AS receipts,
       SUM(resultCode = 0) AS succeeded,
       SUM(payloadBytes) AS payloadBytes,
       MIN(createdAt) AS oldestUnix, MAX(createdAt) AS newestUnix
FROM (
    SELECT method, resultCode, createdAt, OCTET_LENGTH(resultPayload) AS payloadBytes,
       CASE WHEN createdAt >= UNIX_TIMESTAMP() - 86400 THEN '01_lt_1d'
            WHEN createdAt >= UNIX_TIMESTAMP() - 7 * 86400 THEN '02_1_7d'
            WHEN createdAt >= UNIX_TIMESTAMP() - 30 * 86400 THEN '03_7_30d'
            WHEN createdAt >= UNIX_TIMESTAMP() - 90 * 86400 THEN '04_30_90d'
            ELSE '05_90d_plus' END AS ageBucket
    FROM asset_command
) AS ageSummary
GROUP BY method, ageBucket
ORDER BY method, ageBucket;

SELECT 'reward' AS kind, status, COUNT(*) AS orders, SUM(OCTET_LENGTH(payload)) AS payloadBytes
FROM reward_order GROUP BY status
UNION ALL
SELECT 'bid', status, COUNT(*), SUM(OCTET_LENGTH(payload))
FROM bid_order GROUP BY status
UNION ALL
SELECT kind, status, COUNT(*), SUM(OCTET_LENGTH(payload))
FROM trade_order GROUP BY kind, status;

SELECT method, resultCode, COUNT(*) AS receipts
FROM asset_command GROUP BY method, resultCode ORDER BY method, resultCode;
SELECT 'archive_size', COUNT(*) AS archived, COALESCE(SUM(OCTET_LENGTH(resultPayload)),0) AS bytes
FROM asset_payload_archive;
