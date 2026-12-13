-- Read only after m23. Run on the same snapshot as audit-assets.sql.
-- Excluded rows need historical evidence. Null references do not imply a missing payment.
SELECT 'auction_closed' AS category, COUNT(*) AS total,
       COUNT(IF(deliveryTracked=1,1,NULL)) AS linked,
       COUNT(IF(deliveryTracked=0,1,NULL)) AS legacy
FROM auction WHERE status IN (1,2,3)
UNION ALL
SELECT 'shop_order',COUNT(*),COUNT(commandId),COUNT(*)-COUNT(commandId) FROM shop_order
UNION ALL
SELECT 'item_log',COUNT(*),COUNT(commandId),COUNT(*)-COUNT(commandId) FROM item_log
UNION ALL
SELECT 'mail_claimed',COUNT(*),COUNT(c.mailId),COUNT(*)-COUNT(c.mailId)
FROM mail m LEFT JOIN (SELECT DISTINCT mailId FROM trade_order WHERE kind='claim' AND status=1) c
ON c.mailId=m.id WHERE m.status=2;

-- One page of unresolved closed auctions. Supply @afterAuctionId to advance.
SELECT id,sellerPid,buyerPid,status,mode,price,curBid,instanceId,tid,num
FROM auction
WHERE deliveryTracked=0 AND status IN (1,2,3) AND id>COALESCE(@afterAuctionId,0)
ORDER BY id LIMIT 100;
