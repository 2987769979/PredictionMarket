-- 报价成交额缺失只影响依赖此字段的规则。BTC5-K 每个启用版本每期保留一条判定。
ALTER TABLE bars MODIFY COLUMN volume DECIMAL(36,12) NULL;
ALTER TABLE signals MODIFY COLUMN direction INT NULL, ADD COLUMN skip_reason VARCHAR(80) NULL;
