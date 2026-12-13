-- Read-only audit after m18. Run against a consistent snapshot or an offline replica.
-- Zero rows means no violations of these rules. Orders predating commandId are excluded.
-- Columns: issue, playerId, commandId. RPC numbers match RpcProtocol.cs.
SELECT 'shop_order_receipt' AS issue, s.pid AS playerId, s.commandId
FROM shop_order s
LEFT JOIN asset_command a ON a.playerId = s.pid AND a.commandId = s.commandId
WHERE s.commandId IS NOT NULL AND (a.method IS NULL OR a.method <> 1026 OR a.resultCode <> 0)
UNION ALL
SELECT 'shop_missing_order', a.playerId, a.commandId
FROM asset_command a
LEFT JOIN shop_order s ON s.pid = a.playerId AND s.commandId = a.commandId
WHERE a.method = 1026 AND a.resultCode = 0 AND s.id IS NULL
UNION ALL
SELECT 'shop_ledger', s.pid, s.commandId
FROM shop_order s
LEFT JOIN item_log l ON l.playerId = s.pid AND l.commandId = s.commandId
WHERE s.commandId IS NOT NULL
GROUP BY s.pid, s.commandId, s.tid, s.delivered, s.cost
HAVING s.delivered IS NULL OR COUNT(l.id) <> 1 + (s.cost <> 0)
    OR SUM(l.deltaCoin) <> -s.cost
    OR SUM(IF(l.tid = s.tid, l.deltaNum, 0)) <> s.delivered
    OR SUM(IF(l.tid = s.tid AND l.deltaNum > 0, 1, 0)) <> 1
    OR SUM(l.deltaCoin <> 0) <> (s.cost <> 0)
UNION ALL
SELECT 'unmatched_ledger', l.playerId, l.commandId
FROM item_log l
LEFT JOIN asset_command a ON a.playerId = l.playerId AND a.commandId = l.commandId
WHERE l.commandId IS NOT NULL AND (a.playerId IS NULL OR a.resultCode <> 0 OR l.entryNo IS NULL)
GROUP BY l.playerId, l.commandId
UNION ALL
SELECT 'bid_ledger', a.playerId, a.commandId
FROM asset_command a
LEFT JOIN item_log l ON l.playerId = a.playerId AND l.commandId = a.commandId
WHERE a.method = 1027 AND a.resultCode = 0
GROUP BY a.playerId, a.commandId
HAVING COUNT(l.id) <> 1 OR SUM(l.deltaCoin) >= 0
UNION ALL
SELECT 'reward_receipt', r.pid, r.commandId
FROM reward_order r
LEFT JOIN asset_command a ON a.playerId = r.pid AND a.commandId = r.commandId
WHERE (r.status = 0 AND a.playerId IS NOT NULL)
   OR (r.status IN (1, 2) AND (a.method IS NULL OR a.method <> 1022
       OR (a.resultCode = 0) <> (r.status = 1) OR a.requestHash <> UNHEX(SHA2(r.payload, 256))))
UNION ALL
SELECT 'reward_overdue', pid, commandId
FROM reward_order WHERE status = 0 AND createdAt < UNIX_TIMESTAMP() - 900
UNION ALL
SELECT 'refund_rejected', pid, commandId
FROM reward_order WHERE status = 2 AND commandId LIKE 'rw-outbid-%'
UNION ALL
SELECT 'reward_missing_order', a.playerId, a.commandId
FROM asset_command a
LEFT JOIN reward_order r ON r.pid = a.playerId AND r.commandId = a.commandId
WHERE a.commandId LIKE 'rw-%' AND r.commandId IS NULL
UNION ALL
SELECT 'life_ticket', p.pid, p.commandId
FROM player_life p
LEFT JOIN asset_command a ON a.playerId = p.pid AND a.commandId = p.commandId
LEFT JOIN item_log l ON l.playerId = p.pid AND l.commandId = p.commandId
WHERE p.commandId IS NOT NULL
GROUP BY p.pid, p.commandId, p.ticketTid, a.method, a.resultCode
HAVING a.method IS NULL OR a.method <> 1028 OR a.resultCode <> 0 OR COUNT(l.id) <> 1
    OR SUM(IF(l.tid = p.ticketTid, l.deltaNum, 0)) <> -1
UNION ALL
SELECT 'life_missing_unlock', a.playerId, a.commandId
FROM asset_command a
LEFT JOIN player_life p ON p.pid = a.playerId AND p.commandId = a.commandId
WHERE a.method = 1028 AND a.resultCode = 0 AND p.pid IS NULL;
