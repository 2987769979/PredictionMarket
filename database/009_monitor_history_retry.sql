-- 记录自动下单每个策略的询价、监控、失败和补单阶段，并允许同一策略安全保留一次重试订单。
CREATE TABLE IF NOT EXISTS prediction_monitor_events(
 id BIGINT PRIMARY KEY AUTO_INCREMENT,
 target BIGINT NOT NULL,
 created BIGINT NOT NULL,
 live BOOL NOT NULL,
 version_id INT NOT NULL,
 direction INT NOT NULL,
 event VARCHAR(32) NOT NULL,
 detail VARCHAR(950) NOT NULL,
 price DECIMAL(24,12),
 minimum DECIMAL(36,18),
 profit_pct DECIMAL(24,8),
 order_id BIGINT,
 external_order VARCHAR(128),
 failure_code VARCHAR(64),
 failure_reason VARCHAR(500),
 is_followup BOOL NOT NULL DEFAULT FALSE,
 KEY ix_monitor_target(target,created),
 KEY ix_monitor_version(version_id,created),
 KEY ix_monitor_event(event,created)
);

ALTER TABLE prediction_orders
    ADD COLUMN attempt_no INT NOT NULL DEFAULT 0,
    ADD COLUMN retry_of BIGINT NULL,
    ADD COLUMN retry_state VARCHAR(16) NOT NULL DEFAULT '',
    ADD COLUMN retry_due BIGINT NULL,
    ADD COLUMN retry_id BIGINT NULL,
    ADD COLUMN failure_code VARCHAR(64) NULL,
    ADD COLUMN failure_reason VARCHAR(500) NULL,
    DROP INDEX uq_prediction_target_version,
    ADD UNIQUE KEY uq_prediction_target_version_attempt(target,version_id,attempt_no),
    ADD KEY ix_prediction_retry(retry_state,retry_due);

-- 旧订单只补录已经有币安订单号的明确未成交回告，不推断历史报价或补单过程。
INSERT INTO prediction_monitor_events
    (target,created,live,version_id,direction,event,detail,minimum,profit_pct,order_id,external_order,is_followup)
SELECT o.target,o.created,o.live,o.version_id,o.direction,'binance_failed',o.detail,o.min_shares,
       CASE WHEN o.amount>0 AND o.min_shares>0 THEN FLOOR((o.min_shares-o.amount)*10000/o.amount)/100 ELSE NULL END,
       o.id,o.external_order,o.is_followup
FROM prediction_orders o
WHERE o.live=1 AND o.status='unfilled' AND o.version_id>0 AND o.external_order IS NOT NULL
  AND NOT EXISTS(SELECT 1 FROM prediction_monitor_events e WHERE e.order_id=o.id AND e.event='binance_failed');
