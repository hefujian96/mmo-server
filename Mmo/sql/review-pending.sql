-- Read only. Use the current database after m22 on a consistent snapshot.
-- Put an exact command ID in @lookup for a single receipt, or leave it NULL for the oldest pending orders.
WITH orders AS (
    SELECT 'reward' AS kind, pid, commandId, status, attempts, createdAt, retryAt,
           NULL AS auctionId, NULL AS bidPrice
      FROM reward_order WHERE (@lookup IS NULL AND status = 0) OR commandId = @lookup
    UNION ALL
    SELECT 'bid', pid, commandId, status, attempts, createdAt, NULL, auctionId, price
      FROM bid_order WHERE (@lookup IS NULL AND status = 0) OR commandId = @lookup
    UNION ALL
    SELECT kind, pid, commandId, status, NULL, createdAt, NULL, NULLIF(auctionId,0), amount
      FROM trade_order WHERE (@lookup IS NULL AND status = 0) OR commandId = @lookup OR claimOrderId = @lookup
), sampled AS (
    SELECT * FROM orders ORDER BY createdAt, commandId LIMIT 100
)
SELECT s.kind, s.commandId, s.pid, s.auctionId, s.bidPrice, s.status, s.attempts,
       UNIX_TIMESTAMP() - s.createdAt AS ageSeconds, FROM_UNIXTIME(s.retryAt) AS nextRewardAttempt,
       a.resultCode, a.assetVersion,
       (SELECT COALESCE(SUM(l.deltaCoin),0) FROM item_log l
          WHERE l.playerId = s.pid AND l.commandId = s.commandId) AS netCoin,
       (SELECT COUNT(*) FROM item_log l
          WHERE l.playerId = s.pid AND l.commandId = s.commandId) AS ledgerEntries
  FROM sampled s
  LEFT JOIN asset_command a ON a.playerId = s.pid AND a.commandId = s.commandId
 ORDER BY s.createdAt, s.commandId;
