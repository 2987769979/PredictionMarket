-- 上游询价时间与预测市场公布的 BTC 起止价。旧单保留空值，不追填推算行情。
ALTER TABLE prediction_orders
    ADD COLUMN quoted_at BIGINT NULL,
    ADD COLUMN start_price DECIMAL(30,12) NULL,
    ADD COLUMN end_price DECIMAL(30,12) NULL;
