-- Read-only audit after m24. Run against a consistent snapshot or an offline replica.
-- Zero rows means no violations of these rules. Orders predating commandId are excluded.
-- Columns: issue, playerId, commandId or business reference. RPC numbers match RpcProtocol.cs.
-- MailAttachment v1 is 1 version byte + 8/4/4/8 little-endian bytes (coins, tid, count, instance).
WITH delivery AS (
    SELECT q.*, IF(q.mode=1,q.curBid,q.price) AS gross,
        CONCAT(UNHEX('010000000000000000'),REVERSE(UNHEX(LPAD(HEX(q.tid),8,'0'))),
            REVERSE(UNHEX(LPAD(HEX(q.num),8,'0'))),REVERSE(UNHEX(LPAD(HEX(q.instanceId),16,'0')))) AS goods
    FROM auction q WHERE q.deliveryTracked=1 AND q.status<>0
)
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
WHERE a.method = 1028 AND a.resultCode = 0 AND p.pid IS NULL
UNION ALL
SELECT 'bid_receipt', b.pid, b.commandId
FROM bid_order b
LEFT JOIN asset_command a ON a.playerId = b.pid AND a.commandId = b.commandId
WHERE (b.status = 0 AND a.playerId IS NOT NULL)
   OR (b.status IN (1, 2) AND (a.method IS NULL OR a.method <> 1027
       OR (a.resultCode = 0) <> (b.status = 1) OR a.requestHash <> UNHEX(SHA2(b.payload, 256))))
UNION ALL
SELECT 'bid_amount', b.pid, b.commandId
FROM bid_order b
LEFT JOIN item_log l ON l.playerId = b.pid AND l.commandId = b.commandId
WHERE b.status = 1
GROUP BY b.pid, b.commandId, b.price
HAVING COUNT(l.id) <> 1 OR SUM(l.deltaCoin) <> -b.price
UNION ALL
SELECT 'bid_refund', b.pid, b.commandId
FROM bid_order b
LEFT JOIN reward_order r ON r.pid = b.previousBidder
    AND r.commandId = CONCAT('rw-outbid-',b.auctionId,'-',b.previousCount)
LEFT JOIN item_log l ON l.playerId = r.pid AND l.commandId = r.commandId
WHERE b.status = 1 AND b.previousBidder > 0 AND b.previousBid > 0
GROUP BY b.pid, b.commandId, b.previousBid, r.status
HAVING r.status IS NULL OR r.status = 2
    OR (r.status = 1 AND (COUNT(l.id) <> 1 OR SUM(l.deltaCoin) <> b.previousBid))
UNION ALL
SELECT 'bid_overdue', pid, commandId
FROM bid_order WHERE status = 0 AND (attempts >= 5 OR createdAt < UNIX_TIMESTAMP() - 900)
UNION ALL
SELECT 'trade_receipt', t.pid, t.commandId
FROM trade_order t
LEFT JOIN asset_command a ON a.playerId=t.pid AND a.commandId=t.commandId
WHERE (t.status=0 AND (a.playerId IS NOT NULL OR t.createdAt < UNIX_TIMESTAMP()-900))
   OR (t.status<>0 AND (a.method IS NULL OR a.method<>IF(t.kind='sell',1013,1023)
       OR NOT (a.resultCode <=> t.resultCode) OR (t.status=1)<>(a.resultCode=0)
       OR a.requestHash<>UNHEX(SHA2(t.payload,256))))
UNION ALL
SELECT 'trade_order_missing', a.playerId, a.commandId
FROM asset_command a
LEFT JOIN trade_order t ON t.pid=a.playerId AND t.commandId=a.commandId
WHERE (a.commandId LIKE 'trd-%' OR a.commandId LIKE 'mc-%') AND t.pid IS NULL
UNION ALL
SELECT 'trade_escrow', t.pid, t.commandId
FROM trade_order t
LEFT JOIN auction q ON q.id=t.auctionId
LEFT JOIN item_log l ON l.playerId=t.pid AND l.commandId=t.commandId
WHERE t.kind='sell' AND t.status=1
GROUP BY t.pid, t.commandId, t.amount, q.sellerPid, q.price, q.instanceId, q.tid, q.num
HAVING q.sellerPid IS NULL OR q.sellerPid<>t.pid OR q.price<>t.amount OR COUNT(l.id)<>1
    OR SUM(IF(l.instanceId=q.instanceId AND l.tid=q.tid, l.deltaNum, 0))<>-q.num
UNION ALL
SELECT 'trade_debit', t.pid, t.commandId
FROM trade_order t
LEFT JOIN item_log l ON l.playerId=t.pid AND l.commandId=t.commandId
WHERE t.kind IN ('buy','send') AND t.status=1
GROUP BY t.pid, t.commandId, t.amount
HAVING COUNT(l.id)<>(t.amount>0) OR COALESCE(SUM(l.deltaCoin),0)<>-t.amount
UNION ALL
SELECT 'trade_delivery', t.pid, t.commandId
FROM trade_order t
LEFT JOIN mail m ON m.id=t.mailId
LEFT JOIN auction q ON q.id=t.auctionId
LEFT JOIN mail b ON b.id=t.buyerMailId
WHERE t.status=1 AND t.kind IN ('buy','send') AND
  (m.id IS NULL OR (t.kind='send' AND m.fromPid<>t.pid)
   OR (t.kind='buy' AND (q.id IS NULL OR q.status<>1 OR q.mode<>0 OR NOT(q.buyerPid <=> t.pid)
       OR q.price<>t.amount OR m.toPid<>q.sellerPid OR b.id IS NULL OR b.toPid<>t.pid OR b.fromPid<>q.sellerPid
       OR NOT (b.attachment <=> CONCAT(UNHEX('010000000000000000'),REVERSE(UNHEX(LPAD(HEX(q.tid),8,'0'))),
          REVERSE(UNHEX(LPAD(HEX(q.num),8,'0'))),REVERSE(UNHEX(LPAD(HEX(q.instanceId),16,'0')))))))
   OR NOT (m.attachment <=> IF(t.amount=0,NULL,
      CONCAT(UNHEX('01'),REVERSE(UNHEX(LPAD(HEX(IF(t.kind='buy', t.amount - (t.amount DIV 20),t.amount)),16,'0'))),
             UNHEX('00000000000000000000000000000000')))))
UNION ALL
SELECT 'claim_batch', b.pid, b.orderId
FROM mail_claim_batch b
LEFT JOIN trade_order t ON t.pid=b.pid AND t.claimOrderId=b.orderId
GROUP BY b.pid,b.orderId,b.expected,b.mailId
HAVING COUNT(t.commandId)<>b.expected OR COUNT(DISTINCT t.mailId)<>b.expected OR b.expected>50
    OR (b.mailId<>0 AND (b.expected<>1 OR MAX(t.mailId)<>b.mailId)) OR SUM(t.kind<>'claim')>0
UNION ALL
SELECT 'claim_parent', t.pid, t.commandId
FROM trade_order t
LEFT JOIN mail_claim_batch b ON b.pid=t.pid AND b.orderId=t.claimOrderId
WHERE t.kind='claim' AND b.pid IS NULL
UNION ALL
SELECT 'claim_duplicate', MIN(pid), MIN(commandId)
FROM trade_order WHERE kind='claim' AND status=1 GROUP BY mailId HAVING COUNT(*)>1
UNION ALL
SELECT 'claim_ledger', c.pid, c.commandId
FROM (
    SELECT t.pid,t.commandId,t.amount,m.id,m.toPid,m.status,
        COALESCE(CAST(CONV(HEX(REVERSE(SUBSTR(m.attachment,2,8))),16,10) AS UNSIGNED),0) AS coins,
        COALESCE(CAST(CONV(HEX(REVERSE(SUBSTR(m.attachment,10,4))),16,10) AS UNSIGNED),0) AS templateId,
        COALESCE(CAST(CONV(HEX(REVERSE(SUBSTR(m.attachment,14,4))),16,10) AS UNSIGNED),0) AS quantity,
        m.attachment IS NOT NULL AND (OCTET_LENGTH(m.attachment)<>25 OR ORD(m.attachment)<>1) AS malformed
    FROM trade_order t LEFT JOIN mail m ON m.id=t.mailId
    WHERE t.kind='claim' AND t.status=1
) c
LEFT JOIN (
    SELECT playerId,commandId,COUNT(*) AS entries,SUM(deltaCoin) AS coins,
           SUM(deltaNum) AS quantity,MAX(IF(deltaNum>0,tid,0)) AS templateId
    FROM item_log WHERE commandId LIKE 'mc-%' GROUP BY playerId,commandId
) l ON l.playerId=c.pid AND l.commandId=c.commandId
WHERE c.id IS NULL OR c.toPid<>c.pid OR c.status<>2 OR c.malformed OR c.amount<>c.coins
    OR COALESCE(l.entries,0)<>((c.coins>0)+(c.quantity>0)) OR COALESCE(l.coins,0)<>c.coins
    OR COALESCE(l.quantity,0)<>c.quantity OR COALESCE(l.templateId,0)<>c.templateId
UNION ALL
SELECT 'auction_proceeds', d.sellerPid, CONCAT('auction-',d.id)
FROM delivery d
LEFT JOIN mail s ON s.id=d.sellerMailId
WHERE d.status=1 AND (s.id IS NULL OR s.toPid<>d.sellerPid OR s.fromPid<>0 OR d.gross<=0
    OR NOT(s.attachment <=> CONCAT(UNHEX('01'),REVERSE(UNHEX(LPAD(HEX(d.gross - (d.gross DIV 20)),16,'0'))),
             UNHEX('00000000000000000000000000000000'))))
UNION ALL
SELECT 'auction_goods', d.buyerPid, CONCAT('auction-',d.id)
FROM delivery d
LEFT JOIN mail b ON b.id=d.buyerMailId
WHERE d.status=1 AND (d.buyerPid<=0 OR d.sellerPid=d.buyerPid OR b.id IS NULL
    OR b.toPid<>d.buyerPid OR b.fromPid<>d.sellerPid OR NOT (b.attachment <=> d.goods)
    OR (d.mode=1 AND d.curBidder<>d.buyerPid))
UNION ALL
SELECT 'auction_return', d.sellerPid, CONCAT('auction-',d.id)
FROM delivery d
LEFT JOIN mail m ON m.id=d.sellerMailId
WHERE d.status IN (2,3) AND (m.id IS NULL OR m.toPid<>d.sellerPid OR NOT(m.attachment <=> d.goods)
    OR d.buyerMailId IS NOT NULL OR d.buyerPid<>0 OR d.curBidder<>0)
UNION ALL
SELECT 'auction_duplicate_mail', MIN(x.pid), CONCAT('mail-',x.mailId)
FROM (
    SELECT sellerPid AS pid, sellerMailId AS mailId FROM delivery
    UNION ALL
    SELECT buyerPid, buyerMailId FROM delivery
) x WHERE x.mailId IS NOT NULL GROUP BY x.mailId HAVING COUNT(*)>1
UNION ALL
SELECT 'auction_winner', b.pid, b.commandId
FROM bid_order b LEFT JOIN auction q ON q.id=b.auctionId
WHERE b.status=1 AND (q.id IS NULL OR q.mode<>1 OR q.bidCount<=b.previousCount
    OR (q.bidCount=b.previousCount+1 AND (q.curBid<>b.price OR q.curBidder<>b.pid)))
UNION ALL
SELECT 'auction_order_mail', t.pid, t.commandId
FROM trade_order t JOIN auction q ON q.id=t.auctionId
WHERE t.kind='buy' AND t.status=1 AND q.deliveryTracked=1
    AND (NOT (t.mailId <=> q.sellerMailId) OR NOT (t.buyerMailId <=> q.buyerMailId))
UNION ALL
SELECT 'archive_payload', a.playerId, a.commandId
FROM asset_command a LEFT JOIN asset_payload_archive h USING(playerId,commandId)
WHERE (a.archiveHash IS NULL AND h.playerId IS NOT NULL) OR (a.archiveHash IS NOT NULL
    AND (h.playerId IS NULL OR OCTET_LENGTH(a.resultPayload)<>0 OR a.archiveHash<>UNHEX(SHA2(h.resultPayload,256))));
