-- 只在确定要提交时写入一笔订单。未达标的观察记录不占下单额度。
ALTER TABLE prediction_orders
    ADD COLUMN is_followup BOOL NOT NULL DEFAULT FALSE,
    ADD COLUMN min_shares DECIMAL(36,18) NULL;
